using System;
using System.Collections.Generic;
using TMPro;
using UnityEditor;
using UnityEditor.IMGUI.Controls;
using UnityEngine;
using UnityTools.Localization;

namespace UnityTools.Editor.Localization
{
    /// <summary>번역 키 목록(키 → 묶음·원문). CSV 나 설정이 바뀌면 다시 만든다.</summary>
    public class LocKeyCache : AssetPostprocessor
    {
        private static Dictionary<string, (string table, string source)> _keys;

        public static Dictionary<string, (string table, string source)> Keys
        {
            get
            {
                if (_keys != null) return _keys;

                _keys = new Dictionary<string, (string, string)>(StringComparer.Ordinal);
                var settings = LocProject.FindSettings();
                if (settings == null) return _keys;

                foreach (var sheet in LocProject.LoadSheets(settings))
                    for (int r = 1; r < sheet.RowCount; r++)
                    {
                        string key = sheet.Key(r);
                        if (key.Length > 0 && key[0] != '#')
                            _keys.TryAdd(key, (sheet.Name, sheet.Get(r, settings.sourceLanguage)));
                    }

                return _keys;
            }
        }

        private static void OnPostprocessAllAssets(string[] imported, string[] deleted, string[] moved, string[] movedFrom)
        {
            foreach (var list in new[] { imported, deleted, moved })
                foreach (string path in list)
                    if (path.EndsWith(".csv", StringComparison.OrdinalIgnoreCase) || path.EndsWith(LocSettings.ResourceName + ".asset"))
                    {
                        _keys = null;
                        return;
                    }
        }
    }

    [CustomPropertyDrawer(typeof(LocKeyAttribute))]
    public class LocKeyDrawer : PropertyDrawer
    {
        private const float ButtonWidth = 22f;

        public override float GetPropertyHeight(SerializedProperty property, GUIContent label) =>
            string.IsNullOrEmpty(property.stringValue)
                ? EditorGUIUtility.singleLineHeight
                : EditorGUIUtility.singleLineHeight * 2 + EditorGUIUtility.standardVerticalSpacing;

        public override void OnGUI(Rect position, SerializedProperty property, GUIContent label)
        {
            var line = new Rect(position.x, position.y, position.width, EditorGUIUtility.singleLineHeight);
            var field = new Rect(line.x, line.y, line.width - ButtonWidth - 2, line.height);
            var button = new Rect(field.xMax + 2, line.y, ButtonWidth, line.height);

            EditorGUI.PropertyField(field, property, label);

            if (GUI.Button(button, EditorGUIUtility.IconContent("d_Search Icon"), EditorStyles.miniButton))
            {
                // 목록은 인스펙터가 다시 그려진 뒤에 답한다 — 그때는 이 property 가 낡아 있으므로 대상과 경로만 들고 간다.
                var targets = property.serializedObject.targetObjects;
                string path = property.propertyPath;
                new KeyDropdown(new AdvancedDropdownState(), key => Pick(targets, path, key)).Show(field);
            }

            string value = property.stringValue;
            if (string.IsNullOrEmpty(value)) return;

            var hint = new Rect(EditorGUI.IndentedRect(line).x + EditorGUIUtility.labelWidth, line.yMax + EditorGUIUtility.standardVerticalSpacing,
                line.width - EditorGUIUtility.labelWidth, line.height);

            if (LocKeyCache.Keys.TryGetValue(value, out var found))
                EditorGUI.LabelField(hint, $"{found.table} · {found.source}", EditorStyles.miniLabel);
            else
            {
                var style = new GUIStyle(EditorStyles.miniLabel) { normal = { textColor = new Color(0.9f, 0.35f, 0.3f) } };
                EditorGUI.LabelField(hint, "번역 파일에 없는 키입니다", style);
            }
        }

        // 고르면 원문을 글자에 바로 넣어 편집 화면에서도 그 글로 보이게 한다.
        private static void Pick(UnityEngine.Object[] targets, string path, string key)
        {
            var owner = new SerializedObject(targets);
            var property = owner.FindProperty(path);
            if (property == null) return;

            property.stringValue = key;
            owner.ApplyModifiedProperties();

            if (!LocKeyCache.Keys.TryGetValue(key, out var found) || string.IsNullOrEmpty(found.source)) return;

            foreach (var target in targets)
            {
                var text = new SerializedObject(target).FindProperty("text")?.objectReferenceValue as TMP_Text;
                if (text == null) continue;

                var serialized = new SerializedObject(text);
                serialized.FindProperty("m_text").stringValue = found.source;
                serialized.ApplyModifiedProperties();
            }
        }

        private class KeyDropdown : AdvancedDropdown
        {
            private readonly Action<string> _picked;

            public KeyDropdown(AdvancedDropdownState state, Action<string> picked) : base(state)
            {
                _picked = picked;
                minimumSize = new Vector2(360, 400);
            }

            protected override AdvancedDropdownItem BuildRoot()
            {
                var root = new AdvancedDropdownItem("번역 키");
                var groups = new Dictionary<string, AdvancedDropdownItem>();
                int id = 0;

                foreach (var pair in LocKeyCache.Keys)
                {
                    if (!groups.TryGetValue(pair.Value.table, out var group))
                    {
                        group = new AdvancedDropdownItem(pair.Value.table);
                        groups[pair.Value.table] = group;
                        root.AddChild(group);
                    }

                    string source = pair.Value.source.Replace("\n", " ");
                    if (source.Length > 24) source = source[..24] + "…";
                    group.AddChild(new KeyItem($"{pair.Key}   {source}", pair.Key, id++));
                }

                return root;
            }

            protected override void ItemSelected(AdvancedDropdownItem item)
            {
                if (item is KeyItem key) _picked(key.Key);
            }
        }

        private class KeyItem : AdvancedDropdownItem
        {
            public readonly string Key;

            public KeyItem(string label, string key, int itemId) : base(label)
            {
                Key = key;
                id = itemId;
            }
        }
    }
}
