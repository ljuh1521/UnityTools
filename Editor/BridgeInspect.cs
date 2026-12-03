using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace UnityTools.Editor
{
    /// <summary>
    /// 오브젝트에 붙은 부품의 값을 글로 적는다 — 에이전트 브릿지 명령 <c>inspect</c>. 플레이 중 값을 보려고
    /// 프로젝트에 시험 코드를 넣고 컴파일·재진입을 되풀이하지 않게 한다.
    ///
    /// 공개 속성은 getter 를 실제로 부른다. 읽기만 해도 무언가를 만드는 속성은 아래에서 거른다.
    /// </summary>
    [InitializeOnLoad]
    public static class BridgeInspect
    {
        private const int LineLimit = 600;
        private const int ObjectLimit = 5;
        private const int ListPreview = 5;
        private const string Digits = "0.####";

        // 읽기만 해도 사본을 만들어 원본 자산과 연결을 끊거나(Renderer.material, MeshFilter.mesh), 다시 그리게 하는
        // 속성(Graphic.materialForRendering). 재질 타입 속성은 이름과 상관없이 따로 거른다(TMP 의 fontMaterial 등).
        private static readonly HashSet<string> Unsafe = new() { "mesh", "materialForRendering" };

        // 모든 부품에 붙는 기본 속성 — 매번 찍으면 볼 값이 묻힌다.
        private static readonly HashSet<Type> BaseTypes = new()
        {
            typeof(Object), typeof(Component), typeof(Behaviour), typeof(MonoBehaviour)
        };

        static BridgeInspect()
        {
            if (AssetDatabase.IsAssetImportWorkerProcess()) return;

            AgentBridge.Register("inspect", Inspect);
        }

        /// <summary>inspect &lt;이름·경로·부품 이름&gt; [부품] [필드]</summary>
        private static bool Inspect(string argument, StringBuilder report)
        {
            var words = AgentBridge.SplitWords(argument);

            if (words.Count == 0)
            {
                report.AppendLine("!! 형식: inspect <오브젝트 이름·경로 또는 부품 이름> [부품] [필드]");
                return false;
            }

            // 이름에 공백이 있어도 따옴표 없이 되게(Main Camera) — 가장 긴 앞부분부터 맞는 오브젝트를 찾는다.
            List<Transform> objects = null;
            int used = 0;

            for (int n = Math.Min(words.Count, 8); n >= 1 && objects == null; n--)
            {
                var found = BridgeTree.Find(string.Join(" ", words.Take(n)));

                if (found.Count > 0)
                {
                    objects = found;
                    used = n;
                }
            }

            string target = string.Join(" ", words.Take(Math.Max(used, 1)));
            string part = used > 0 && words.Count > used ? words[used] : null;
            string member = used > 0 && words.Count > used + 1 ? words[used + 1] : null;

            // 이름이 맞는 오브젝트가 없으면 부품 이름으로 찾는다 — 그때는 그 부품만 본다.
            if (objects == null)
            {
                target = words[0];

                var byType = Object.FindObjectsByType<Component>(FindObjectsInactive.Include, FindObjectsSortMode.None)
                    .Where(c => c != null && SameName(c.GetType().Name, target)).ToList();

                if (byType.Count == 0)
                {
                    report.AppendLine($"!! 찾지 못했습니다: {words[0]} (오브젝트 이름·경로와 부품 이름 모두, 꺼진 것까지)");
                    return false;
                }

                part = target;
                member = words.Count > 1 ? words[1] : null;

                // 호출마다 순서가 달라지면 「앞의 5개」가 매번 바뀐다.
                objects = byType.Select(c => c.transform).Distinct().OrderBy(BridgeTree.PathOf, StringComparer.Ordinal).ToList();
            }

            var lines = new List<string>();

            if (objects.Count > ObjectLimit)
                lines.Add($"!! {objects.Count}개가 맞아 앞의 {ObjectLimit}개만 적습니다 — 경로를 더 붙여 좁히세요.");

            foreach (Transform t in objects.Take(ObjectLimit))
            {
                lines.Add($"[{t.gameObject.scene.name}] {BridgeTree.PathOf(t)}" + (t.gameObject.activeInHierarchy ? "" : "  [꺼짐]"));

                // 부품을 안 고르면 Transform 은 뺀다 — 행렬·방향 값이 길게 붙어 볼 값을 묻는다. 고르면 적는다.
                var components = t.GetComponents<Component>()
                    .Where(c => part == null ? !(c is Transform) : c != null && SameName(c.GetType().Name, part)).ToList();

                if (components.Count == 0)
                {
                    lines.Add(part == null ? "  (Transform 밖의 부품 없음)" : $"  !! 부품이 없습니다: {part}");
                    continue;
                }

                foreach (Component c in components)
                {
                    if (c == null)
                    {
                        lines.Add("  (없는 스크립트)");
                        continue;
                    }

                    lines.Add($"  {c.GetType().Name}" + (BridgeTree.IsOff(c) ? "  꺼짐" : ""));
                    WriteMembers(c, c.GetType(), member, 2, member != null, lines);
                }

                if (lines.Count > LineLimit) break;
            }

            foreach (string line in lines.Take(LineLimit)) report.Append("   ").AppendLine(line);

            if (lines.Count > LineLimit)
                report.AppendLine($"!! {LineLimit}줄에서 끊었습니다 — 부품이나 필드 이름을 붙여 좁히세요.");

            return false;
        }

        private static void WriteMembers(object owner, Type type, string only, int level, bool expand, List<string> lines)
        {
            string pad = new string(' ', level * 2);
            bool any = false;

            List<(string name, Func<object, object> read)> members;

            try { members = Members(type).ToList(); }
            catch (Exception e)
            {
                lines.Add($"{pad}!! 값 목록을 읽지 못했습니다({e.GetType().Name})");
                return;
            }

            foreach (var (name, read) in members)
            {
                if (only != null && !SameName(name, only)) continue;

                any = true;
                string shown;
                object value = null;

                // 게임 코드의 getter·ToString 이 던져도 그 줄만 잃는다 — 배치가 끊기면 뒤의 stop 이 사라진다.
                try
                {
                    value = read(owner);
                    shown = Format(value);
                }
                catch (Exception e)
                {
                    Exception inner = e is TargetInvocationException { InnerException: { } i } ? i : e;
                    lines.Add($"{pad}{name}  (읽지 못함: {inner.GetType().Name})");
                    continue;
                }

                lines.Add($"{pad}{name}  {shown}");

                // 이름을 콕 집었으면 한 단 더 펼친다 — 묶음 값(구조체·클래스)의 속을 보려는 것이다.
                if (expand && Expandable(value)) WriteMembers(value, value.GetType(), null, level + 1, false, lines);

                if (lines.Count > LineLimit) return;
            }

            if (!any && only != null) lines.Add($"{pad}!! 그 이름의 값이 없습니다: {only}");
        }

        private static IEnumerable<(string name, Func<object, object> read)> Members(Type type)
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            var seen = new HashSet<string>();

            for (Type t = type; t != null && !BaseTypes.Contains(t) && t != typeof(object); t = t.BaseType)
            {
                foreach (FieldInfo f in t.GetFields(flags | BindingFlags.DeclaredOnly))
                {
                    if (f.IsDefined(typeof(ObsoleteAttribute))) continue;
                    if (!f.IsPublic && !f.IsDefined(typeof(SerializeField))) continue;
                    if (f.Name.Contains("<")) continue;
                    if (seen.Add(f.Name)) yield return (f.Name, f.GetValue);
                }

                foreach (PropertyInfo p in t.GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly))
                {
                    if (!p.CanRead || p.GetIndexParameters().Length > 0) continue;
                    if (p.IsDefined(typeof(ObsoleteAttribute))) continue;
                    if (!SafeToRead(p)) continue;
                    if (seen.Add(p.Name)) yield return (p.Name, p.GetValue);
                }
            }
        }

        /// <summary>
        /// 재질을 돌려주는 속성은 공유본(이름에 shared)만 읽는다 — 나머지는 읽는 순간 사본을 만든다(Renderer.material,
        /// TMP 의 fontMaterial).
        /// </summary>
        private static bool SafeToRead(PropertyInfo p)
        {
            if (Unsafe.Contains(p.Name)) return false;

            Type type = p.PropertyType;
            bool material = typeof(Material).IsAssignableFrom(type) ||
                            (type.IsArray && typeof(Material).IsAssignableFrom(type.GetElementType()));

            return !material || p.Name.IndexOf("shared", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static string Format(object value)
        {
            switch (value)
            {
                case null:
                    return "null";
                case Object unity:
                    return unity == null ? "없음(지워짐)" : $"{unity.name} ({unity.GetType().Name})";
                case string s:
                    return "\"" + (s.Length > 200 ? s.Substring(0, 200) + "…" : s).Replace("\n", "\\n") + "\"";
                // 기본 ToString 은 소수 둘째 자리에서 반올림해 0.004 가 0.00 으로 보인다.
                case Vector2 v2: return v2.ToString(Digits);
                case Vector3 v3: return v3.ToString(Digits);
                case Vector4 v4: return v4.ToString(Digits);
                case Quaternion q: return q.ToString(Digits);
                case Color color: return color.ToString(Digits);
                case Rect rect: return rect.ToString(Digits);
                case Bounds bounds: return bounds.ToString(Digits);
                case IList list:
                    var head = list.Cast<object>().Take(ListPreview).Select(Format);
                    return $"{list.Count}개 [{string.Join(", ", head)}{(list.Count > ListPreview ? ", …" : "")}]";
                case ICollection collection:
                    return $"{collection.Count}개";
                default:
                    // 행렬처럼 여러 줄로 나오는 값이 응답 줄을 깨지 않게 한 줄로 편다.
                    return value.ToString().Replace("\r", "").Replace("\n", " | ").Replace('\t', ' ');
            }
        }

        /// <summary>
        /// 한 단 더 펼칠 값인가. ToString 을 따로 정하지 않은 묶음 값은 타입 이름만 찍히므로(ColorBlock 등) 펼친다.
        /// </summary>
        private static bool Expandable(object value)
        {
            if (value == null || value is string || value is Object || value is IEnumerable) return false;

            Type type = value.GetType();
            if (type.IsPrimitive || type.IsEnum) return false;

            Type declared = type.GetMethod("ToString", Type.EmptyTypes)?.DeclaringType;

            return declared == null || declared == typeof(object) || declared == typeof(ValueType) ||
                   type.Namespace?.StartsWith("UnityEngine") != true;
        }

        private static bool SameName(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    }
}
