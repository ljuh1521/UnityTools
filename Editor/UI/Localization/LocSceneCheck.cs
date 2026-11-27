using System.Collections.Generic;
using System.Linq;
using TMPro;
using UnityEditor;
using UnityEngine;
using UnityTools.Localization;
using UnityTools.UI;

namespace UnityTools.Editor.Localization
{
    /// <summary>
    /// 프리팹에서 번역되지 않을 글자를 찾는다 — 번역 키 없이 글이 박힌 글자, 번역 파일에 없는 키를 가리키는 글자.
    /// 코드가 실행 중에 채우는 글자(닉네임 등)도 키가 없으면 걸린다 — 목록을 보고 사람이 가린다.
    /// 씬 파일은 열지 않는다(사람이 열어 둔 씬을 바꾸지 않으려고) — 씬에 직접 놓은 글자는 못 본다.
    /// </summary>
    public static class LocSceneCheck
    {
        [EditorValidator("번역 안 된 글자", 40)]
        public static void Validate()
        {
            var settings = LocProject.FindSettings();
            if (settings == null)
            {
                Debug.Log("[번역 안 된 글자] 번역 설정이 없어 건너뜁니다.");
                return;
            }

            var issues = Find(settings, out int prefabs);
            foreach (var issue in issues.Take(30)) Debug.LogWarning($"[번역 안 된 글자] {issue.Where} — {issue.Message}", issue.Context);

            string more = issues.Count > 30 ? $" (앞 30개만 적음 — 전부는 번역 창의 「번역 안 된 글자 찾기」)" : "";
            Debug.Log($"[번역 안 된 글자] 프리팹 {prefabs}개에서 {issues.Count}곳{more} · 씬 파일은 보지 않았습니다.");
        }

        public static List<LocProject.Issue> Find(LocSettings settings) => Find(settings, out _);

        public static List<LocProject.Issue> Find(LocSettings settings, out int prefabCount)
        {
            var keys = new HashSet<string>();
            foreach (var sheet in LocProject.LoadSheets(settings))
                for (int r = 1; r < sheet.RowCount; r++)
                    keys.Add(sheet.Key(r));

            var issues = new List<LocProject.Issue>();
            string[] guids = AssetDatabase.FindAssets("t:Prefab", new[] { "Assets" });
            prefabCount = guids.Length;

            foreach (string guid in guids)
            {
                string path = AssetDatabase.GUIDToAssetPath(guid);
                var root = AssetDatabase.LoadAssetAtPath<GameObject>(path);
                if (root == null) continue;

                var keyed = new HashSet<TMP_Text>();
                foreach (var textUI in root.GetComponentsInChildren<TextUI>(true))
                {
                    var serialized = new SerializedObject(textUI);
                    string key = serialized.FindProperty("key")?.stringValue;
                    var target = serialized.FindProperty("text")?.objectReferenceValue as TMP_Text;
                    if (string.IsNullOrEmpty(key)) continue;

                    if (target != null) keyed.Add(target);
                    if (!keys.Contains(key) && !FromNestedSource(textUI, "key"))
                        Add(path, textUI.transform, root, $"번역 파일에 없는 키입니다: {key}");
                }

                foreach (var text in root.GetComponentsInChildren<TMP_Text>(true))
                {
                    if (keyed.Contains(text) || !HasWords(text.text) || FromNestedSource(text, "m_text")) continue;

                    string shown = text.text.Replace("\n", " ");
                    if (shown.Length > 30) shown = shown[..30] + "…";
                    Add(path, text.transform, root, $"번역 키 없이 글이 박혀 있습니다: \"{shown}\"");
                }
            }

            return issues;

            void Add(string path, Transform where, GameObject root, string message) =>
                issues.Add(new LocProject.Issue
                {
                    Where = $"{System.IO.Path.GetFileNameWithoutExtension(path)}/{AnimationUtility.CalculateTransformPath(where, root.transform)}",
                    Message = message,
                    Context = root
                });
        }

        // 안쪽 프리팹에서 온 값을 그대로 쓰는 자리는 그 안쪽 프리팹에서 한 번만 센다 — 바깥마다 다시 세면 같은 글자가
        // 품은 프리팹 수만큼 쌓인다.
        private static bool FromNestedSource(Object component, string property)
        {
            if (PrefabUtility.GetCorrespondingObjectFromSource(component) == null) return false;

            var serialized = new SerializedObject(component);
            var field = serialized.FindProperty(property);
            return field != null && !field.prefabOverride;
        }

        private static bool HasWords(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;

            foreach (char c in text)
                if (char.IsLetter(c)) return true;

            return false;
        }
    }
}
