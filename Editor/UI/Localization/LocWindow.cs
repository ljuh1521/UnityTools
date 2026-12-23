using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;
using UnityTools.Localization;

namespace UnityTools.Editor.Localization
{
    /// <summary>언어와 번역 묶음을 더하고, 줄을 고치고, 고칠 곳을 보여 준다.</summary>
    public class LocWindow : EditorWindow
    {
        [MenuItem(UnityToolsMenu.Root + "번역", false, 30)]
        public static void Open() => GetWindow<LocWindow>("번역");

        private const string PendingPrefix = "UnityTools.Loc.Pending:";

        private LocSettings _settings;
        private List<LocSheet> _sheets = new();
        private List<LocProject.Issue> _issues = new();
        private List<LocProject.Issue> _sceneIssues = new();
        private Dictionary<string, int> _empty = new();
        private readonly Dictionary<(LocSheet, int), string> _rowIssues = new();

        private int _sheetIndex;
        private string _target = "";
        private string _search = "";
        private bool _emptyOnly;
        private Vector2 _leftScroll, _rowScroll, _issueScroll;

        private string _newCode = "", _newDisplay = "", _newTable = "", _newKey = "";

        private LocSheet Sheet => _sheetIndex >= 0 && _sheetIndex < _sheets.Count ? _sheets[_sheetIndex] : null;
        private bool AnyDirty => _sheets.Any(s => s.Dirty);

        private void OnEnable() => Reload(true);

        // 컴파일·플레이 진입 때도 불린다. 여기서 물으면 확인창이 떠 편집기가 멈추므로, 저장 안 한 내용은 묻지 않고
        // 맡겨 뒀다가 다시 켜질 때 되살린다. 묻는 것은 창을 닫을 때(OnDestroy)다.
        private void OnDisable()
        {
            foreach (var sheet in _sheets.Where(s => s.Dirty))
            {
                SessionState.SetString(PendingPrefix + sheet.Path, sheet.Csv.Write());
                SessionState.SetString(PendingPrefix + "stamp:" + sheet.Path, sheet.Stamp);
            }
        }

        private void OnDestroy()
        {
            if (AnyDirty && EditorUtility.DisplayDialog("번역", "저장하지 않은 번역이 있습니다. 저장할까요?", "저장", "버리기"))
                SaveAll();

            foreach (var sheet in _sheets) ClearPending(sheet);
        }

        // 엑셀·AI·다른 편집기가 CSV 를 바꾸면, 창에서 안 고친 묶음은 새로 읽는다. 고친 묶음은 저장할 때 묻는다.
        private void OnProjectChange()
        {
            bool changed = false;
            for (int i = 0; i < _sheets.Count; i++)
            {
                if (_sheets[i].Dirty || !_sheets[i].ChangedOutside()) continue;

                var fresh = LocProject.LoadSheet(_settings, _sheets[i].Table);
                if (fresh == null) continue;
                _sheets[i] = fresh;
                changed = true;
            }

            if (!changed) return;
            Recheck();
            Repaint();
        }

        private void Reload(bool restorePending = false)
        {
            _settings = LocProject.FindSettings();
            _sheets = LocProject.LoadSheets(_settings);
            if (_settings != null && string.IsNullOrEmpty(_target)) _target = OtherLanguage();

            foreach (var sheet in _sheets)
            {
                if (restorePending) RestorePending(sheet);
                ClearPending(sheet);
            }

            Recheck();
        }

        // 맡겨 둔 지문을 그대로 쓴다 — 그사이 바깥에서 파일이 바뀌었으면 저장할 때 걸려 묻는다.
        private static void RestorePending(LocSheet sheet)
        {
            // 없는 키는 null 이 아니라 빈 글자로 온다. 맡긴 CSV 는 머리 줄이 있어 비지 않는다.
            string text = SessionState.GetString(PendingPrefix + sheet.Path, "");
            if (string.IsNullOrEmpty(text) || sheet.ReadOnly) return;

            sheet.Csv = LocCsv.Parse(text);
            sheet.Stamp = SessionState.GetString(PendingPrefix + "stamp:" + sheet.Path, sheet.Stamp);
            sheet.Dirty = true;
        }

        private static void ClearPending(LocSheet sheet)
        {
            SessionState.EraseString(PendingPrefix + sheet.Path);
            SessionState.EraseString(PendingPrefix + "stamp:" + sheet.Path);
        }

        private string OtherLanguage() =>
            _settings.languages.Select(l => l.code).FirstOrDefault(c => c != _settings.sourceLanguage) ?? "";

        private void Recheck()
        {
            _issues.Clear();
            _rowIssues.Clear();
            if (_settings == null) return;

            _issues = LocProject.Check(_settings, _sheets);
            _empty = LocProject.EmptyCounts(_settings, _sheets);

            foreach (var issue in _issues)
            {
                if (issue.Sheet == null) continue;
                var id = (issue.Sheet, issue.Row);
                _rowIssues[id] = _rowIssues.TryGetValue(id, out var before) ? before + "\n" + issue.Message : issue.Message;
            }
        }

        private void SaveAll()
        {
            for (int i = 0; i < _sheets.Count; i++)
            {
                var sheet = _sheets[i];
                if (!sheet.Dirty || sheet.Save() != LocSheet.SaveResult.ChangedOutside) continue;

                int choice = EditorUtility.DisplayDialogComplex("번역",
                    $"{sheet.Name} 파일이 창에서 읽은 뒤 바깥에서 바뀌었습니다. 창에서 고친 내용으로 덮으면 바깥에서 바꾼 내용이 사라집니다.",
                    "바깥 것 읽기", "취소", "덮어쓰기");

                if (choice == 2) sheet.Save(true);
                else if (choice == 0) _sheets[i] = LocProject.LoadSheet(_settings, sheet.Table) ?? sheet;
            }

            EditorUtility.SetDirty(_settings);
            AssetDatabase.SaveAssets();
            LocKeys.Generate(_settings, _sheets);
            Loc.Reload();
            Recheck();
        }

        private void OnGUI()
        {
            if (_settings == null)
            {
                EditorGUILayout.HelpBox("번역 설정이 없습니다.", MessageType.Info);
                if (GUILayout.Button("번역 설정 만들기", GUILayout.Width(160)))
                {
                    var created = LocProject.CreateSettings();
                    if (created != null && created.tables.Count == 0) LocProject.CreateTable(created, "UI");
                    Reload();
                }
                return;
            }

            DrawToolbar();

            using (new EditorGUILayout.HorizontalScope())
            {
                using (var scroll = new EditorGUILayout.ScrollViewScope(_leftScroll, GUILayout.Width(260)))
                {
                    _leftScroll = scroll.scrollPosition;
                    DrawLanguages();
                    EditorGUILayout.Space(8);
                    DrawTables();
                }

                using (new EditorGUILayout.VerticalScope())
                {
                    DrawRows();
                    DrawIssues();
                }
            }
        }

        private void DrawToolbar()
        {
            using (new EditorGUILayout.HorizontalScope(EditorStyles.toolbar))
            {
                using (new EditorGUI.DisabledScope(!AnyDirty))
                    if (GUILayout.Button(AnyDirty ? "저장 *" : "저장", EditorStyles.toolbarButton, GUILayout.Width(60))) SaveAll();

                if (GUILayout.Button("다시 읽기", EditorStyles.toolbarButton, GUILayout.Width(70)))
                {
                    if (!AnyDirty || EditorUtility.DisplayDialog("번역", "저장하지 않은 변경을 버리고 다시 읽을까요?", "다시 읽기", "취소"))
                        Reload();
                }

                if (GUILayout.Button("글자 모음 내보내기", EditorStyles.toolbarButton, GUILayout.Width(120)))
                    LocCharSet.Export(_settings, _sheets);

                if (GUILayout.Button("번역 안 된 글자 찾기", EditorStyles.toolbarButton, GUILayout.Width(130)))
                    _sceneIssues = LocSceneCheck.Find(_settings);

                GUILayout.FlexibleSpace();

                if (GUILayout.Button("설정", EditorStyles.toolbarButton, GUILayout.Width(50)))
                    Selection.activeObject = _settings;
            }
        }

        private void DrawLanguages()
        {
            EditorGUILayout.LabelField("언어", EditorStyles.boldLabel);

            var codes = _settings.languages.Select(l => l.code).ToArray();
            LanguagePopup("원문 언어", ref _settings.sourceLanguage, codes);
            LanguagePopup("대신 쓸 언어", ref _settings.fallbackLanguage, codes);

            for (int i = 0; i < _settings.languages.Count; i++)
            {
                var language = _settings.languages[i];

                using (new EditorGUILayout.HorizontalScope())
                {
                    EditorGUILayout.LabelField(language.code, GUILayout.Width(60));

                    EditorGUI.BeginChangeCheck();
                    language.displayName = EditorGUILayout.TextField(language.displayName);
                    if (EditorGUI.EndChangeCheck()) EditorUtility.SetDirty(_settings);

                    EditorGUILayout.LabelField(_empty.TryGetValue(language.code, out int empty) && empty > 0 ? $"빈 {empty}" : "",
                        GUILayout.Width(50));

                    if (GUILayout.Button("×", GUILayout.Width(20))) RemoveLanguage(language);
                }
            }

            using (new EditorGUILayout.HorizontalScope())
            {
                _newCode = EditorGUILayout.TextField(_newCode, GUILayout.Width(60));
                _newDisplay = EditorGUILayout.TextField(_newDisplay);

                using (new EditorGUI.DisabledScope(string.IsNullOrWhiteSpace(_newCode) || _settings.Find(_newCode.Trim()) != null))
                    if (GUILayout.Button("언어 추가", GUILayout.Width(70))) AddLanguage();
            }

            EditorGUILayout.LabelField("코드 · 그 언어로 쓴 이름 (예: ja · 日本語)", EditorStyles.miniLabel);
        }

        private void LanguagePopup(string label, ref string value, string[] codes)
        {
            int index = Array.IndexOf(codes, value);
            EditorGUI.BeginChangeCheck();
            index = EditorGUILayout.Popup(label, index, codes);
            if (!EditorGUI.EndChangeCheck() || index < 0) return;

            value = codes[index];
            EditorUtility.SetDirty(_settings);
            Recheck();
        }

        private void AddLanguage()
        {
            string code = _newCode.Trim();
            _settings.languages.Add(new LocLanguage { code = code, displayName = _newDisplay.Trim() });
            foreach (var sheet in _sheets) sheet.EnsureColumn(code);

            _newCode = _newDisplay = "";
            if (string.IsNullOrEmpty(_target) || _target == _settings.sourceLanguage) _target = code;
            SaveAll();
        }

        private void RemoveLanguage(LocLanguage language)
        {
            if (language.code == _settings.sourceLanguage || language.code == _settings.fallbackLanguage)
            {
                string role = language.code == _settings.sourceLanguage ? "원문 언어" : "대신 쓸 언어";
                ShowNotification(new GUIContent($"{role}는 뺄 수 없습니다"));
                return;
            }

            if (!EditorUtility.DisplayDialog("언어 빼기",
                    $"{language.code}({language.displayName}) 를 빼면 모든 묶음에서 그 언어의 번역이 지워집니다.", "빼기", "취소"))
                return;

            _settings.languages.Remove(language);
            foreach (var sheet in _sheets) sheet.RemoveColumn(language.code);
            if (_target == language.code) _target = OtherLanguage();
            SaveAll();
        }

        private void DrawTables()
        {
            EditorGUILayout.LabelField("번역 묶음", EditorStyles.boldLabel);

            for (int i = 0; i < _sheets.Count; i++)
            {
                var sheet = _sheets[i];
                string label = sheet.Name + (sheet.Dirty ? " *" : "") + $"  ({sheet.RowCount - 1}줄)";

                if (GUILayout.Toggle(i == _sheetIndex, label, "Button") && i != _sheetIndex)
                {
                    _sheetIndex = i;
                    _rowScroll = Vector2.zero;
                }
            }

            if (Sheet != null)
            {
                EditorGUI.BeginChangeCheck();
                Sheet.Table.pairCheck = EditorGUILayout.ToggleLeft(
                    new GUIContent("이름·설명 짝 확인", "켜면 이름 줄(키)과 설명 줄(키.Desc)이 둘 다 있는지 검사합니다."),
                    Sheet.Table.pairCheck);
                Sheet.Table.longByDefault = EditorGUILayout.ToggleLeft(
                    new GUIContent("기본으로 길어도 됨", "줄마다 따로 정하지 않은 줄은 원문보다 길어도 경고하지 않습니다."),
                    Sheet.Table.longByDefault);
                if (EditorGUI.EndChangeCheck())
                {
                    EditorUtility.SetDirty(_settings);
                    Recheck();
                }
            }

            using (new EditorGUILayout.HorizontalScope())
            {
                _newTable = EditorGUILayout.TextField(_newTable);

                using (new EditorGUI.DisabledScope(string.IsNullOrWhiteSpace(_newTable)))
                    if (GUILayout.Button("묶음 추가", GUILayout.Width(70)))
                    {
                        // 다른 묶음의 저장 안 한 변경을 지키려고 새 묶음만 읽어 붙인다.
                        var sheet = LocProject.LoadSheet(_settings, LocProject.CreateTable(_settings, _newTable.Trim()));
                        _newTable = "";
                        if (sheet != null)
                        {
                            _sheets.Add(sheet);
                            _sheetIndex = _sheets.Count - 1;
                        }

                        Recheck();
                    }
            }
        }

        private void DrawRows()
        {
            var sheet = Sheet;
            if (sheet == null)
            {
                EditorGUILayout.HelpBox("왼쪽에서 번역 묶음을 추가하세요.", MessageType.Info);
                return;
            }

            if (sheet.ReadOnly) EditorGUILayout.HelpBox($"{sheet.Error} — 읽기만 합니다.", MessageType.Warning);

            string source = _settings.sourceLanguage;
            var targets = _settings.languages.Select(l => l.code).Where(c => c != source).ToArray();

            using (new EditorGUILayout.HorizontalScope())
            {
                _search = EditorGUILayout.TextField(_search, EditorStyles.toolbarSearchField);
                _emptyOnly = GUILayout.Toggle(_emptyOnly, "빈 칸만", GUILayout.Width(60));

                int index = Array.IndexOf(targets, _target);
                index = EditorGUILayout.Popup(Math.Max(index, 0), targets, GUILayout.Width(90));
                if (targets.Length > 0) _target = targets[index];
            }

            using (new EditorGUILayout.HorizontalScope())
            {
                GUILayout.Label("키", EditorStyles.miniBoldLabel, GUILayout.Width(160));
                GUILayout.Label("종류", EditorStyles.miniBoldLabel, GUILayout.Width(70));
                GUILayout.Label(new GUIContent("설명", "무엇에 쓰이는 말인지 · {0}=뜻"), EditorStyles.miniBoldLabel, GUILayout.Width(170));
                GUILayout.Label(new GUIContent("길게", "켜면 원문보다 길어도 경고하지 않습니다."), EditorStyles.miniBoldLabel, GUILayout.Width(32));
                GUILayout.Label(source, EditorStyles.miniBoldLabel);
                GUILayout.Label(_target, EditorStyles.miniBoldLabel);
                GUILayout.Space(24);
            }

            int remove = -1;

            using (var scroll = new EditorGUILayout.ScrollViewScope(_rowScroll))
            {
                _rowScroll = scroll.scrollPosition;

                foreach (int r in DisplayOrder(sheet))
                {
                    if (!Visible(sheet, r, source)) continue;

                    string key = sheet.Key(r);
                    bool isDesc = key.EndsWith(Loc.DescSuffix, StringComparison.Ordinal) &&
                                  LocProject.RowOf(sheet, key[..^Loc.DescSuffix.Length]) > 0;

                    var color = GUI.backgroundColor;
                    if (_rowIssues.TryGetValue((sheet, r), out string problem)) GUI.backgroundColor = new Color(1f, 0.75f, 0.7f);

                    using (new EditorGUILayout.HorizontalScope())
                    {
                        Cell(sheet, r, Loc.KeyColumn, isDesc ? "  └ " : "", 160, false);

                        int type = LocTypes.IndexOf(sheet.Get(r, Loc.TypeColumn).Trim());
                        int picked = EditorGUILayout.Popup(type, LocTypes.Labels, GUILayout.Width(70));
                        if (picked != type && picked >= 0) sheet.Set(r, Loc.TypeColumn, LocTypes.Names[picked]);

                        Cell(sheet, r, Loc.NoteColumn, "", 170, false);

                        bool isLong = sheet.IsLong(r);
                        bool toggled = EditorGUILayout.Toggle(isLong, GUILayout.Width(32));
                        if (toggled != isLong) sheet.Set(r, Loc.LongColumn, toggled ? "true" : "false");

                        Cell(sheet, r, source, "", 0, true);
                        Cell(sheet, r, _target, "", 0, true);

                        if (GUILayout.Button(new GUIContent("×", problem ?? "이 줄 지우기"), GUILayout.Width(20))) remove = r;
                    }

                    GUI.backgroundColor = color;
                }
            }

            if (remove > 0)
            {
                sheet.RemoveRow(remove);
                Recheck();
            }

            using (new EditorGUILayout.HorizontalScope())
            {
                _newKey = EditorGUILayout.TextField(_newKey, GUILayout.Width(220));

                bool exists = _sheets.Any(s => LocProject.RowOf(s, _newKey.Trim()) > 0);
                using (new EditorGUI.DisabledScope(string.IsNullOrWhiteSpace(_newKey) || exists || sheet.ReadOnly))
                    if (GUILayout.Button(exists ? "이미 있는 키" : "줄 추가", GUILayout.Width(90)))
                    {
                        sheet.AddRow(_newKey.Trim());
                        _newKey = "";
                        _rowScroll.y = float.MaxValue;
                        Recheck();
                    }

                GUILayout.FlexibleSpace();
            }
        }

        private void Cell(LocSheet sheet, int row, string column, string prefix, float width, bool area)
        {
            string value = sheet.Get(row, column);
            EditorGUI.BeginChangeCheck();

            string edited;
            if (area)
                edited = EditorGUILayout.TextArea(value, GUILayout.MinWidth(120));
            else
            {
                if (prefix.Length > 0) GUILayout.Label(prefix, GUILayout.Width(24));
                edited = EditorGUILayout.TextField(value, GUILayout.Width(width - (prefix.Length > 0 ? 28 : 0)));
            }

            if (EditorGUI.EndChangeCheck())
            {
                sheet.Set(row, column, edited);
                Recheck();
            }
        }

        /// <summary>설명 줄(키.Desc)을 이름 줄 바로 아래에 붙여 보인다. 파일 순서는 바꾸지 않는다.</summary>
        private static IEnumerable<int> DisplayOrder(LocSheet sheet)
        {
            var descOf = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int r = 1; r < sheet.RowCount; r++)
            {
                string key = sheet.Key(r);
                if (key.EndsWith(Loc.DescSuffix, StringComparison.Ordinal)) descOf[key[..^Loc.DescSuffix.Length]] = r;
            }

            var placed = new HashSet<int>();
            for (int r = 1; r < sheet.RowCount; r++)
            {
                if (placed.Contains(r)) continue;

                string key = sheet.Key(r);
                if (key.EndsWith(Loc.DescSuffix, StringComparison.Ordinal) &&
                    LocProject.RowOf(sheet, key[..^Loc.DescSuffix.Length]) > 0) continue;

                placed.Add(r);
                yield return r;

                if (descOf.TryGetValue(key, out int desc) && placed.Add(desc)) yield return desc;
            }
        }

        private bool Visible(LocSheet sheet, int row, string source)
        {
            if (_emptyOnly && (sheet.Get(row, _target).Length > 0 || sheet.Get(row, source).Length == 0)) return false;
            if (string.IsNullOrEmpty(_search)) return true;

            foreach (string cell in sheet.Csv.Rows[row])
                if (cell != null && cell.IndexOf(_search, StringComparison.OrdinalIgnoreCase) >= 0) return true;

            return false;
        }

        private void DrawIssues()
        {
            var all = _issues.Concat(_sceneIssues).ToList();
            if (all.Count == 0)
            {
                EditorGUILayout.LabelField("고칠 곳 없음 — 겹친 키·숫자 자리·표시·길이·짝을 봤습니다.", EditorStyles.miniLabel);
                return;
            }

            EditorGUILayout.LabelField($"고칠 곳 {all.Count}", EditorStyles.boldLabel);

            using var scroll = new EditorGUILayout.ScrollViewScope(_issueScroll, GUILayout.MaxHeight(160));
            _issueScroll = scroll.scrollPosition;

            foreach (var issue in all)
            {
                bool rowAlive = issue.Sheet != null && issue.Row > 0 && issue.Row < issue.Sheet.RowCount;
                string where = rowAlive ? $"{issue.Sheet.Name} · {issue.Sheet.Key(issue.Row)}" : issue.Where;
                if (!GUILayout.Button($"{where} — {issue.Message}", EditorStyles.label)) continue;

                if (rowAlive)
                {
                    _sheetIndex = _sheets.IndexOf(issue.Sheet);
                    _search = issue.Sheet.Key(issue.Row);
                    _emptyOnly = false;
                }
                else if (issue.Context != null) EditorGUIUtility.PingObject(issue.Context);
            }
        }
    }
}
