using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.PackageManager;
using UnityEngine;
using UnityEngine.UI;
using UnityTools.UI;

namespace UnityTools.Editor
{
    /// <summary>
    /// 부품(<see cref="ButtonUI"/>·<see cref="OutlineUI"/> 등 <see cref="GenericUI"/>)이 다시 그릴 때 바꿔 버리는 그림 값이
    /// 프리팹에 다르게 저장돼 있으면 알린다.
    ///
    /// 부품은 안쪽 그림의 스프라이트·모서리 배율·색을 자기 칸(<c>targetSprite</c>·<c>unitMultiplier</c>·<c>imageColor</c>…)으로
    /// 다시 넣는다. 그래서 안쪽 그림에 값을 직접 넣으면 <b>프리팹 미리보기에선 맞아 보이고, 코드가 그 부품의 상태를 바꾸거나
    /// "➤ Apply UI"를 누르는 순간 되돌아간다</b>(2026-10-15 DefenceR 에서 플레이 화면으로 발견). 칸마다 규칙을 두지 않고
    /// "다시 그리면 달라지는가"를 직접 잰다.
    ///
    /// 프리팹을 따로 열어 다시 그리고 저장하지 않고 닫으므로 프리팹은 바뀌지 않는다. 씬은 보지 않는다(열면 편집 상태가 바뀐다).
    /// 꺼진 층(테두리·그림자를 안 쓰는 버튼)은 화면에 안 나오므로 세지 않는다.
    ///
    /// <b>기준선</b>: 이미 있던 자리를 <see cref="BaselinePath"/>에 적어 두면 새로 생긴 자리만 경고한다. 파일이 없으면 전부 알린다.
    /// </summary>
    public static class OwnedImageDriftValidator
    {
        /// <summary>훑을 폴더. 프로젝트에서 <c>[InitializeOnLoadMethod]</c>로 바꿀 수 있다.</summary>
        public static string[] Folders = { "Assets" };

        /// <summary>기준선 파일. 이미 쌓인 기준선이 있으면 그 경로를 넣는다.</summary>
        public static string BaselinePath = "ProjectSettings/OwnedImageDrift.txt";

        private const string Tag = "[부품 그림 덮어쓰기 검사]";
        private const string CallName = "call UnityTools.Editor.OwnedImageDriftValidator.";

        private readonly struct Snapshot
        {
            public readonly Sprite Sprite;
            public readonly float Ppu;
            public readonly Color Color;
            public readonly Image.Type Type;

            public Snapshot(Image image)
            {
                Sprite = image.sprite;
                Ppu = image.pixelsPerUnitMultiplier;
                Color = image.color;
                Type = image.type;
            }
        }

        private sealed class Scan
        {
            /// <summary>자리 → 알림 문구. 자리는 "프리팹 → 노드 [달라진 칸]"이라 값만 바뀌면 같은 자리로 센다.</summary>
            public readonly Dictionary<string, string> Found = new();

            public readonly List<string> Unseen = new();
            public int Prefabs;
        }

        [EditorValidator("부품 그림 덮어쓰기 검사", 15)]
        public static void Validate()
        {
            var scan = Collect();
            var baseline = ReadBaseline();
            string seen = $"부품이 든 프리팹 {scan.Prefabs}개 · " +
                          (baseline != null ? $"기준선의 옛 자리 {baseline.Count}곳은 안 셈" : "기준선 없음") + " · 씬은 안 봄";

            WarnUnseen(scan);

            if (scan.Prefabs == 0)
            {
                Debug.LogWarning($"{Tag} 부품이 든 프리팹을 하나도 못 찾았습니다({string.Join(", ", Folders)}). 깨끗하다는 뜻이 아닙니다.");
                return;
            }

            if (baseline != null && scan.Unseen.Count == 0)
            {
                var gone = baseline.Where(known => !scan.Found.ContainsKey(known)).ToList();
                if (gone.Count > 0)
                    Debug.Log($"{Tag} 기준선에 있던 {gone.Count}곳이 더는 안 걸립니다(고쳐졌거나 이름이 바뀜). " +
                              $"맞으면 {CallName}PruneBaseline 으로 목록에서 지우세요:\n  " + string.Join("\n  ", gone));
            }

            var fresh = scan.Found.Where(pair => baseline == null || !baseline.Contains(pair.Key))
                .Select(pair => pair.Value).ToList();

            if (fresh.Count > 0)
            {
                Debug.LogWarning($"{Tag} 프리팹에 저장된 그림 값과 부품이 다시 그린 값이 다른 자리 {fresh.Count}곳({seen}) — " +
                                 "부품 상태가 바뀌거나 Apply UI 를 누르면 → 오른쪽 값으로 바뀝니다. 안쪽 그림이 아니라 정하는 부품의 칸" +
                                 "(targetSprite·unitMultiplier·imageColor 등)을 고치세요." +
                                 (baseline == null ? $" 지금 있는 자리를 두고 새 자리만 보려면 {CallName}CreateBaseline 을 부르세요." : "") +
                                 "\n  " + string.Join("\n  ", fresh));
                return;
            }

            Debug.Log($"{Tag} {(scan.Unseen.Count == 0 ? "이상 없음" : "본 곳에는 이상 없음")} ({seen}).");
        }

        /// <summary>기준선 파일을 처음 한 번 만든다. 이미 있으면 덮어쓰지 않는다(새 위반을 목록에 넣는 길이 되지 않게).</summary>
        public static void CreateBaseline()
        {
            if (File.Exists(BaselinePath))
            {
                Debug.LogError($"{Tag} 기준선이 이미 있어 덮어쓰지 않습니다({BaselinePath}).");
                return;
            }

            var scan = Collect();
            if (!Complete(scan)) return;

            WriteBaseline(scan.Found.Keys);
            Debug.Log($"{Tag} 기준선 {scan.Found.Count}곳 저장({BaselinePath}).");
        }

        /// <summary>기준선에서 더는 안 걸리는 자리를 지운다(줄이기만). 검사가 스스로 고치지 않게 따로 부를 때만 돈다.</summary>
        public static void PruneBaseline()
        {
            var baseline = ReadBaseline();
            if (baseline == null)
            {
                Debug.LogError($"{Tag} 기준선 파일이 없습니다({BaselinePath}).");
                return;
            }

            var scan = Collect();
            if (!Complete(scan)) return;

            var gone = baseline.Where(known => !scan.Found.ContainsKey(known)).ToList();
            if (gone.Count == 0)
            {
                Debug.Log($"{Tag} 지울 자리가 없습니다(기준선 {baseline.Count}곳).");
                return;
            }

            WriteBaseline(baseline.Except(gone));
            Debug.Log($"{Tag} 기준선에서 {gone.Count}곳 지움(프리팹 {scan.Prefabs}개 읽음, 남은 {baseline.Count - gone.Count}곳):\n  " +
                      string.Join("\n  ", gone));
        }

        // 못 본 프리팹의 자리는 "없어진 것"과 구분되지 않으므로, 다 본 때에만 기준선을 쓴다.
        private static bool Complete(Scan scan)
        {
            WarnUnseen(scan);
            if (scan.Unseen.Count == 0 && scan.Prefabs > 0) return true;

            Debug.LogError($"{Tag} 다 보지 못해 기준선을 쓰지 않았습니다(부품이 든 프리팹 {scan.Prefabs}개, 못 본 것 {scan.Unseen.Count}개).");
            return false;
        }

        private static void WarnUnseen(Scan scan)
        {
            if (scan.Unseen.Count > 0)
                Debug.LogWarning($"{Tag} 못 본 것 {scan.Unseen.Count}개:\n  " + string.Join("\n  ", scan.Unseen));
        }

        private static Scan Collect()
        {
            var scan = new Scan();
            var folders = new List<string>();

            foreach (string folder in Folders)
            {
                if (AssetDatabase.IsValidFolder(folder)) folders.Add(folder);
                else scan.Unseen.Add($"{folder}: 폴더가 없습니다");
            }

            // 패키지를 고칠 수 있게 문 프로젝트(SDK Host)에서는 패키지 프리팹도 본다. 받아 쓰는 쪽은 고칠 수 없으니 안 본다.
            var info = UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(GenericUI).Assembly);
            if (info is { source: PackageSource.Local or PackageSource.Embedded }) folders.Add(info.assetPath);

            // 빈 배열을 주면 유니티가 프로젝트 전체를 찾는다.
            if (folders.Count == 0) return scan;

            foreach (string guid in AssetDatabase.FindAssets("t:Prefab", folders.ToArray()).Distinct())
            {
                string path = AssetDatabase.GUIDToAssetPath(guid);
                GameObject root = null;

                try
                {
                    root = PrefabUtility.LoadPrefabContents(path);
                    Compare(path, root, scan);
                }
                catch (Exception e)
                {
                    scan.Unseen.Add($"{path}: {e.GetType().Name} {e.Message}");
                }
                finally
                {
                    if (root != null) PrefabUtility.UnloadPrefabContents(root);
                }
            }

            return scan;
        }

        private static void Compare(string path, GameObject root, Scan scan)
        {
            var owners = root.GetComponentsInChildren<GenericUI>(true);
            if (owners.Length == 0) return;

            var before = root.GetComponentsInChildren<Image>(true).ToDictionary(i => i, i => new Snapshot(i));

            // 부모부터 — 안쪽 부품이 바깥 부품의 결과를 다시 덮는 실제 순서와 같다.
            foreach (var owner in owners) owner.UpdateGenericUI(true);
            scan.Prefabs++;

            foreach (var (image, old) in before)
            {
                if (image == null || !image.gameObject.activeSelf || !image.enabled) continue;

                var diffs = Diff(old, new Snapshot(image));
                if (diffs.Count == 0) continue;

                var owner = image.GetComponentsInParent<GenericUI>(true)
                    .FirstOrDefault(g => g.gameObject != image.gameObject) ?? image.GetComponent<GenericUI>();
                string node = PathOf(image.transform, root.transform);
                string key = $"{path} → {node} [{string.Join(",", diffs.Select(d => d.field))}]";

                scan.Found[key] = $"{path} — {node} (정하는 부품: " +
                                  $"{(owner != null ? $"{owner.name}의 {owner.GetType().Name}" : "?")}): " +
                                  string.Join(", ", diffs.Select(d => d.text));
            }
        }

        private static List<(string field, string text)> Diff(Snapshot a, Snapshot b)
        {
            var diffs = new List<(string, string)>();
            if (a.Sprite != b.Sprite) diffs.Add(("그림", $"그림 {Name(a.Sprite)} → {Name(b.Sprite)}"));
            if (!Mathf.Approximately(a.Ppu, b.Ppu)) diffs.Add(("모서리 배율", $"모서리 배율 {a.Ppu} → {b.Ppu}"));
            if (!SameColor(a.Color, b.Color))
                diffs.Add(("색", $"색 #{ColorUtility.ToHtmlStringRGBA(a.Color)} → #{ColorUtility.ToHtmlStringRGBA(b.Color)}"));
            if (a.Type != b.Type) diffs.Add(("방식", $"방식 {a.Type} → {b.Type}"));
            return diffs;
        }

        // 0~255 칸으로 옮기면 같은 색이 되는 차이는 넘긴다.
        private static bool SameColor(Color a, Color b) =>
            Mathf.Abs(a.r - b.r) < 0.5f / 255f && Mathf.Abs(a.g - b.g) < 0.5f / 255f &&
            Mathf.Abs(a.b - b.b) < 0.5f / 255f && Mathf.Abs(a.a - b.a) < 0.5f / 255f;

        private static string Name(Sprite sprite) => sprite != null ? sprite.name : "없음";

        private static string PathOf(Transform node, Transform root)
        {
            var names = new List<string>();
            for (var t = node; t != null && t != root; t = t.parent) names.Add(t.name);
            names.Reverse();
            return string.Join("/", names);
        }

        private static SortedSet<string> ReadBaseline()
        {
            if (!File.Exists(BaselinePath)) return null;

            return new SortedSet<string>(File.ReadAllLines(BaselinePath)
                .Where(line => !string.IsNullOrWhiteSpace(line)).Select(line => line.Trim()));
        }

        private static void WriteBaseline(IEnumerable<string> keys)
        {
            string folder = Path.GetDirectoryName(BaselinePath);
            if (!string.IsNullOrEmpty(folder)) Directory.CreateDirectory(folder);

            File.WriteAllLines(BaselinePath, new SortedSet<string>(keys));
            if (BaselinePath.StartsWith("Assets/")) AssetDatabase.ImportAsset(BaselinePath);
        }
    }
}
