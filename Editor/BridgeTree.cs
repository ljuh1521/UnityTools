using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace UnityTools.Editor
{
    /// <summary>
    /// 열린 씬의 오브젝트 계층을 글로 적는다 — 에이전트 브릿지 명령 <c>tree</c>. 플레이 중이면 게임이 만든 것과
    /// DontDestroyOnLoad 로 넘긴 것까지, 꺼진 오브젝트와 붙은 부품 이름도 함께 적는다.
    /// </summary>
    [InitializeOnLoad]
    public static class BridgeTree
    {
        private const int LineLimit = 1500;

        // 플레이 하나 동안 DontDestroyOnLoad 씬은 바뀌지 않는다 — 한 번 찾으면 플레이가 끝날 때까지 쓴다.
        // wait-until exists 가 0.5초마다 Find 를 부르므로 매번 임시 오브젝트를 만들지 않는다.
        private static Scene _keep;
        private static bool _keepKnown;

        static BridgeTree()
        {
            if (AssetDatabase.IsAssetImportWorkerProcess()) return;

            AgentBridge.Register("tree", Tree);

            EditorApplication.playModeStateChanged += _ => _keepKnown = false;
        }

        /// <summary>tree [이름·경로] [깊이]</summary>
        private static bool Tree(string argument, StringBuilder report)
        {
            string target = argument.Trim();
            int depth = int.MaxValue;

            int space = target.LastIndexOf(' ');
            string last = space < 0 ? target : target.Substring(space + 1);

            if (int.TryParse(last, out int parsed) && parsed >= 0)
            {
                depth = parsed;
                target = space < 0 ? string.Empty : target.Substring(0, space).Trim();
            }

            target = target.Trim('"');

            var lines = new List<string>();
            bool cut = false;

            bool Add(string line)
            {
                if (lines.Count >= LineLimit) { cut = true; return false; }

                lines.Add(line);
                return true;
            }

            if (target.Length == 0)
            {
                foreach (Scene scene in Scenes())
                {
                    if (!Add($"[씬] {SceneName(scene)}")) break;

                    foreach (GameObject root in scene.GetRootGameObjects())
                        if (!Write(root.transform, 0, 1, depth, Add)) break;
                }
            }
            else
            {
                var found = Find(target);

                // 찾은 것 안에 또 찾은 것이 있으면(같은 이름이 겹친 경우) 위의 것을 적을 때 이미 나온다.
                found = found.Where(t => !found.Any(o => o != t && t.IsChildOf(o))).ToList();

                if (found.Count == 0)
                {
                    report.AppendLine($"!! 찾지 못했습니다: {target} (꺼진 오브젝트까지 찾았습니다)");
                    return false;
                }

                foreach (Transform t in found)
                {
                    if (!Add($"[{SceneName(t.gameObject.scene)}] " + Describe(t, PathOf(t), depth == 0))) break;

                    if (depth > 0)
                        for (int i = 0; i < t.childCount; i++)
                            if (!Write(t.GetChild(i), 1, 0, depth, Add)) break;
                }
            }

            foreach (string line in lines) report.Append("   ").AppendLine(line);

            if (cut)
                report.AppendLine($"!! {LineLimit}줄에서 끊었습니다 — 이름이나 깊이를 붙여 좁히세요(tree <이름> <깊이>).");

            return false;
        }

        /// <summary>
        /// 깊이는 시작점(씬의 맨 위 오브젝트, 또는 찾은 오브젝트) 아래로 몇 단까지 펼치는지다. level 은 시작점에서
        /// 몇 단 아래인지, indent 는 그와 별개로 더 들여 쓸 칸. 줄 한도에 닿으면 false — 더 걷지 않는다.
        /// </summary>
        private static bool Write(Transform t, int level, int indent, int depth, Func<string, bool> add)
        {
            bool folded = level >= depth;

            if (!add(new string(' ', (level + indent) * 2) + Describe(t, t.name, folded))) return false;

            if (folded) return true;

            for (int i = 0; i < t.childCount; i++)
                if (!Write(t.GetChild(i), level + 1, indent, depth, add)) return false;

            return true;
        }

        private static string Describe(Transform t, string name, bool folded)
        {
            var line = new StringBuilder(name);

            if (!t.gameObject.activeSelf) line.Append("  [꺼짐]");

            var parts = t.GetComponents<Component>()
                .Where(c => !(c is Transform))
                .Select(c => c == null ? "(없는 스크립트)" : c.GetType().Name + (IsOff(c) ? " 꺼짐" : ""))
                .ToArray();

            if (parts.Length > 0) line.Append("  (").Append(string.Join(", ", parts)).Append(')');

            if (folded && t.childCount > 0) line.Append($"  … 아래 {t.childCount}개");

            return line.ToString();
        }

        /// <summary>
        /// 부품이 꺼져 있는가. Behaviour 만 보면 렌더러·3D 콜라이더처럼 Component 에서 바로 나온 부품의 꺼짐을 놓친다 —
        /// 「왜 안 보이지」를 볼 때 가장 먼저 의심할 부품이다. 그들 모두 공개 <c>enabled</c> 속성을 가지므로 그걸 읽는다
        /// (물리 모듈을 끈 프로젝트에서도 컴파일되게 Collider 타입을 직접 쓰지 않는다).
        /// </summary>
        internal static bool IsOff(Component c)
        {
            if (c == null) return false;
            if (c is Behaviour b) return !b.enabled;

            PropertyInfo enabled = c.GetType().GetProperty("enabled", BindingFlags.Instance | BindingFlags.Public, null, typeof(bool), Type.EmptyTypes, null);

            try { return enabled != null && enabled.CanRead && !(bool)enabled.GetValue(c); }
            catch (Exception) { return false; }
        }

        /// <summary>
        /// 이름, 전체 경로(<c>Canvas/Panel/Button</c>), 또는 경로의 뒷부분(<c>Panel/Button</c>)이 맞는 오브젝트. 꺼진
        /// 것까지 찾는다. 플레이 중이면 DontDestroyOnLoad 씬도 본다.
        /// </summary>
        internal static List<Transform> Find(string target)
        {
            if (string.IsNullOrEmpty(target)) return new List<Transform>();

            // 경로 문자열은 비싸다 — 이름이 마지막 토막과 맞는 것만 경로를 만든다.
            int slash = target.LastIndexOf('/');
            string name = slash < 0 ? target : target.Substring(slash + 1);

            return Scenes().SelectMany(s => s.GetRootGameObjects())
                .SelectMany(r => r.GetComponentsInChildren<Transform>(true))
                .Where(t => string.Equals(t.name, name, StringComparison.Ordinal))
                .Where(t => slash < 0 || PathOf(t).Equals(target, StringComparison.Ordinal) ||
                            PathOf(t).EndsWith("/" + target, StringComparison.Ordinal))
                .ToList();
        }

        private static IEnumerable<Scene> Scenes()
        {
            for (int i = 0; i < SceneManager.sceneCount; i++)
            {
                Scene scene = SceneManager.GetSceneAt(i);
                if (scene.isLoaded) yield return scene;
            }

            var stage = PrefabStageUtility.GetCurrentPrefabStage();
            if (!EditorApplication.isPlaying && stage != null) yield return stage.scene;

            if (!EditorApplication.isPlaying) yield break;

            Scene keep = KeepScene();
            if (keep.IsValid() && keep.rootCount > 0) yield return keep;
        }

        /// <summary>DontDestroyOnLoad 씬은 씬 목록에 안 나온다 — 거기로 하나 보내 그 씬을 얻는다.</summary>
        private static Scene KeepScene()
        {
            if (_keepKnown && _keep.IsValid()) return _keep;

            var probe = new GameObject("__BridgeTreeProbe");
            Object.DontDestroyOnLoad(probe);
            _keep = probe.scene;
            Object.DestroyImmediate(probe);
            _keepKnown = true;

            return _keep;
        }

        private static string SceneName(Scene scene) => string.IsNullOrEmpty(scene.name) ? "(이름 없음)" : scene.name;

        internal static string PathOf(Transform t)
        {
            var names = new List<string>();
            for (; t != null; t = t.parent) names.Add(t.name);
            names.Reverse();

            return string.Join("/", names);
        }
    }
}
