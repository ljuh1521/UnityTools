using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEngine;
using UnityTools.Localization;

namespace UnityTools.Editor.Localization
{
    /// <summary>번역 줄의 종류. 파일에는 영어 이름으로, 창에는 한국어로 보인다.</summary>
    public static class LocTypes
    {
        public static readonly string[] Names = { "Button", "Title", "Name", "Sentence", "Description", "Notice", "Dialogue" };
        public static readonly string[] Labels = { "버튼", "제목", "이름", "문장", "설명문", "알림", "대사" };

        /// <summary>설명문·대사는 길어져도 되는 글이다. 나머지는 원문 폭에 맞춘다.</summary>
        public static bool LongByDefault(string type) => type == "Description" || type == "Dialogue";

        public static int IndexOf(string type) => Array.IndexOf(Names, type);
    }

    /// <summary>CSV 한 장을 편집기에서 다룬다 — 읽은 그대로 고치고, 원래 꼴(BOM·줄바꿈)대로 다시 쓴다.</summary>
    public sealed class LocSheet
    {
        public enum SaveResult { Saved, ChangedOutside, ReadOnly }

        public LocTable Table;
        public string Path;
        public LocCsv Csv;
        public bool Dirty;

        /// <summary>읽은 때 파일 내용의 지문. 저장 직전에 다시 재서 바깥에서 바뀌었는지 본다.</summary>
        public string Stamp;

        /// <summary>읽기만 하는 까닭(UTF-8 이 아님 등). 있으면 고치거나 저장하지 않는다 — 저장하면 원본이 깨진다.</summary>
        public string Error;

        public bool ReadOnly => Error != null;
        public string Name => System.IO.Path.GetFileNameWithoutExtension(Path);
        public List<string> Header => Csv.Rows[0];
        public int RowCount => Csv.Rows.Count;

        private static readonly UTF8Encoding Strict = new(false, true);
        private static readonly UTF8Encoding Plain = new(false);

        public static LocSheet Load(LocTable table)
        {
            if (table?.csv == null) return null;

            string path = AssetDatabase.GetAssetPath(table.csv);
            byte[] bytes = File.ReadAllBytes(path);
            string error = null;
            string text;

            // GetString 은 BOM 을 글자(﻿)로 남긴다 — 그래야 다시 쓸 때 원래 꼴을 지킨다.
            try { text = Strict.GetString(bytes); }
            catch (DecoderFallbackException)
            {
                text = Plain.GetString(bytes);
                error = "UTF-8 이 아닙니다. 엑셀이면 「CSV UTF-8」 형식으로 다시 저장하세요";
            }

            var csv = LocCsv.Parse(text);
            if (error == null && csv.Unclosed) error = "닫히지 않은 따옴표가 있습니다. 파일을 고친 뒤 다시 읽으세요";
            if (csv.Rows.Count == 0) csv.Rows.Add(new List<string> { Loc.KeyColumn });

            var sheet = new LocSheet { Table = table, Path = path, Csv = csv, Stamp = StampOf(bytes), Error = error };
            foreach (string column in new[] { Loc.KeyColumn, Loc.TypeColumn, Loc.NoteColumn, Loc.LongColumn })
                sheet.EnsureColumn(column, false);

            return sheet;
        }

        public static string StampOf(byte[] bytes)
        {
            using var sha = System.Security.Cryptography.SHA1.Create();
            return Convert.ToBase64String(sha.ComputeHash(bytes));
        }

        public bool ChangedOutside() => !File.Exists(Path) || StampOf(File.ReadAllBytes(Path)) != Stamp;

        /// <summary>파일에 쓴다. 읽은 뒤 바깥(엑셀·다른 편집기·AI)에서 바뀌었으면 <paramref name="force"/> 없이는 쓰지 않는다.</summary>
        public SaveResult Save(bool force = false)
        {
            if (ReadOnly) return SaveResult.ReadOnly;
            if (!force && File.Exists(Path) && ChangedOutside()) return SaveResult.ChangedOutside;

            byte[] bytes = Plain.GetBytes(Csv.Write());
            File.WriteAllBytes(Path, bytes);
            Stamp = StampOf(bytes);
            Dirty = false;
            AssetDatabase.ImportAsset(Path);
            return SaveResult.Saved;
        }

        public int Col(string name) => Loc.Column(Header, name);

        public string Get(int row, string column) => Get(row, Col(column));

        public string Get(int row, int column)
        {
            var cells = Csv.Rows[row];
            return column >= 0 && column < cells.Count ? cells[column] ?? "" : "";
        }

        public void Set(int row, string column, string value)
        {
            int index = Col(column);
            if (index < 0 || ReadOnly) return;

            var cells = Csv.Rows[row];
            while (cells.Count <= index) cells.Add("");
            if (cells[index] == value) return;

            cells[index] = value;
            Dirty = true;
        }

        /// <summary>
        /// 열이 없으면 더한다. 읽을 때 채우는 열은 <paramref name="markDirty"/> 를 끈다 — 사람이 고친 것이 아닌데
        /// 「저장 안 함」이 되면 컴파일·플레이 때마다 저장을 묻게 된다. 그 열은 다음에 저장할 때 같이 들어간다.
        /// </summary>
        public bool EnsureColumn(string name, bool markDirty = true)
        {
            if (Col(name) >= 0 || ReadOnly) return false;

            Header.Add(name);
            if (markDirty) Dirty = true;
            return true;
        }

        public bool RemoveColumn(string name)
        {
            int index = Col(name);
            if (index < 0 || ReadOnly) return false;

            foreach (var row in Csv.Rows)
                if (index < row.Count) row.RemoveAt(index);

            Dirty = true;
            return true;
        }

        public string Key(int row) => Get(row, Loc.KeyColumn).Trim();

        /// <summary>그 줄이 길어도 되는가 — 줄에 적힌 값, 없으면 묶음 기본값, 그것도 아니면 종류 기본값.</summary>
        public bool IsLong(int row)
        {
            string value = Get(row, Loc.LongColumn).Trim().ToLowerInvariant();
            if (value is "true" or "1" or "o" or "y") return true;
            if (value is "false" or "0" or "x" or "n") return false;

            return Table.longByDefault || LocTypes.LongByDefault(Get(row, Loc.TypeColumn).Trim());
        }

        public int AddRow(string key)
        {
            if (ReadOnly) return -1;

            var row = new List<string>();
            for (int i = 0; i < Header.Count; i++) row.Add("");
            row[Col(Loc.KeyColumn)] = key;
            Csv.Rows.Add(row);
            Dirty = true;
            return Csv.Rows.Count - 1;
        }

        public void RemoveRow(int row)
        {
            if (ReadOnly || row <= 0 || row >= Csv.Rows.Count) return;

            Csv.Rows.RemoveAt(row);
            Dirty = true;
        }
    }

    public static class LocProject
    {
        public const string DefaultFolder = "Assets/Localization";

        public static LocSettings FindSettings()
        {
            LocSettings found = null;

            foreach (string guid in AssetDatabase.FindAssets("t:" + nameof(LocSettings)))
            {
                string path = AssetDatabase.GUIDToAssetPath(guid);
                var settings = AssetDatabase.LoadAssetAtPath<LocSettings>(path);
                if (settings == null) continue;

                // 게임이 찾는 자리(Resources/LocSettings)에 있는 것을 먼저 쓴다.
                if (path.Contains("/Resources/") && settings.name == LocSettings.ResourceName) return settings;
                found ??= settings;
            }

            return found;
        }

        /// <summary>설정(ko·en)을 만든다. 그 자리에 파일이 이미 있으면(스크립트 연결이 깨진 설정 등) 덮지 않고 null.</summary>
        public static LocSettings CreateSettings()
        {
            string folder = DefaultFolder + "/Resources";
            string path = $"{folder}/{LocSettings.ResourceName}.asset";
            if (File.Exists(path))
            {
                Debug.LogError($"[번역] {path} 가 이미 있는데 번역 설정으로 읽히지 않습니다. 덮지 않았습니다 — 그 파일을 확인하세요.");
                return null;
            }

            Directory.CreateDirectory(folder);

            var settings = ScriptableObject.CreateInstance<LocSettings>();
            settings.languages.Add(new LocLanguage { code = "ko", displayName = "한국어" });
            settings.languages.Add(new LocLanguage { code = "en", displayName = "English" });

            AssetDatabase.CreateAsset(settings, path);
            AssetDatabase.SaveAssets();
            return settings;
        }

        public static List<LocSheet> LoadSheets(LocSettings settings)
        {
            var sheets = new List<LocSheet>();
            if (settings == null) return sheets;

            foreach (var table in settings.tables)
            {
                var sheet = LoadSheet(settings, table);
                if (sheet != null) sheets.Add(sheet);
            }

            return sheets;
        }

        public static LocSheet LoadSheet(LocSettings settings, LocTable table)
        {
            var sheet = LocSheet.Load(table);
            if (sheet == null) return null;

            foreach (var language in settings.languages) sheet.EnsureColumn(language.code, false);
            return sheet;
        }

        /// <summary>새 번역 묶음을 만들어 설정에 넣는다. 열은 기본 넷과 지금 언어들이다.</summary>
        public static LocTable CreateTable(LocSettings settings, string name)
        {
            string path = AssetDatabase.GenerateUniqueAssetPath($"{DefaultFolder}/{name}.csv");
            Directory.CreateDirectory(DefaultFolder);

            var csv = new LocCsv();
            var header = new List<string> { Loc.KeyColumn, Loc.TypeColumn, Loc.NoteColumn, Loc.LongColumn };
            foreach (var language in settings.languages) header.Add(language.code);
            csv.Rows.Add(header);

            File.WriteAllText(path, csv.Write(), new UTF8Encoding(false));
            AssetDatabase.ImportAsset(path);

            var table = new LocTable { csv = AssetDatabase.LoadAssetAtPath<TextAsset>(path) };
            settings.tables.Add(table);
            EditorUtility.SetDirty(settings);
            AssetDatabase.SaveAssets();
            return table;
        }

        // ── 글 폭 ─────────────────────────────────────────────────────────────

        // 둘 다 넘어야 경고한다 — 짧은 말은 배율이, 긴 말은 칸 차이가 쉽게 커진다. DefenceR 의 출시 번역(영·일·중
        // 1326쌍, 길게 표시 안 하는 이름·문장)으로 쟀을 때 1.3배 하나로는 22%, 이 둘로는 2.7%가 걸렸다. 한 프로젝트 표본이다.
        public const float WidthRatio = 1.5f;
        public const float WidthExtra = 4f;

        private static readonly Regex Markup = new(@"<[^<>]+>", RegexOptions.Compiled);
        private static readonly Regex Slot = new(@"\{\d+(?:[^{}]*)\}", RegexOptions.Compiled);

        /// <summary>
        /// 화면에서 차지하는 대략의 폭. 한글·한자·가나 1칸, 영문·숫자 약 0.55칸, 띄어쓰기 0.3칸으로 센다 — 흔한
        /// 고딕 글꼴의 어림값이라 글꼴마다 조금씩 다르다. 표시(&lt;color&gt; 등)는 빼고, 숫자 자리는 2칸으로 친다.
        /// </summary>
        public static float Width(string text)
        {
            if (string.IsNullOrEmpty(text)) return 0f;

            text = Markup.Replace(text, "");
            float width = 0f;

            foreach (Match slot in Slot.Matches(text)) width += 2f;
            text = Slot.Replace(text, "");

            foreach (char c in text)
            {
                if (c == ' ') width += 0.3f;
                else if (c == '\n' || c == '\r') continue;
                else if (IsWide(c)) width += 1f;
                else width += 0.55f;
            }

            return width;
        }

        private static bool IsWide(char c) =>
            (c >= 0x1100 && c <= 0x11FF) || (c >= 0x3000 && c <= 0x9FFF) || (c >= 0xAC00 && c <= 0xD7AF) ||
            (c >= 0xF900 && c <= 0xFAFF) || (c >= 0xFF00 && c <= 0xFF60);

        // ── 검사 ─────────────────────────────────────────────────────────────

        public sealed class Issue
        {
            public LocSheet Sheet;
            public int Row;
            public string Message;

            /// <summary>번역 줄이 아닌 것(프리팹의 글자 등)을 가리킬 때. 누르면 그 자산을 짚는다.</summary>
            public string Where;
            public UnityEngine.Object Context;
        }

        private static readonly Regex SlotNumber = new(@"\{(\d+)", RegexOptions.Compiled);
        private static readonly Regex TagName = new(@"</?([a-zA-Z]+)", RegexOptions.Compiled);

        /// <summary>번역 묶음 전체를 훑어 고칠 곳을 모은다. 빈 칸 수는 따로 센다(<see cref="EmptyCounts"/>).</summary>
        public static List<Issue> Check(LocSettings settings, List<LocSheet> sheets)
        {
            var issues = new List<Issue>();
            var seen = new Dictionary<string, (LocSheet sheet, int row)>(StringComparer.Ordinal);
            string source = settings.sourceLanguage;

            if (settings.Find(source) == null)
                issues.Add(new Issue { Where = "설정", Context = settings, Message = $"원문 언어({source})가 언어 목록에 없습니다" });
            if (settings.Find(settings.fallbackLanguage) == null)
                issues.Add(new Issue { Where = "설정", Context = settings, Message = $"대신 쓸 언어({settings.fallbackLanguage})가 언어 목록에 없습니다" });

            foreach (var sheet in sheets)
            {
                if (sheet.ReadOnly)
                    issues.Add(new Issue { Where = sheet.Name, Context = sheet.Table.csv, Message = sheet.Error + " — 읽기만 합니다" });
                else if (sheet.Col(source) < 0)
                    issues.Add(new Issue { Where = sheet.Name, Context = sheet.Table.csv, Message = $"원문 언어({source}) 열이 없습니다" });

                var keys = new HashSet<string>(StringComparer.Ordinal);

                for (int r = 1; r < sheet.RowCount; r++)
                {
                    string key = sheet.Key(r);
                    if (key.Length == 0)
                    {
                        if (RowHasText(sheet, r)) Add(sheet, r, "키가 비어 있습니다");
                        continue;
                    }

                    if (key[0] == '#') continue;
                    keys.Add(key);

                    if (seen.TryGetValue(key, out var first))
                        Add(sheet, r, $"키가 겹칩니다 — {first.sheet.Name} {first.row}번째 줄에도 있습니다");
                    else seen[key] = (sheet, r);

                    string original = sheet.Get(r, source);
                    if (original.Length == 0) continue;

                    var slots = Slots(original);
                    var tags = Tags(original);
                    float originalWidth = Width(original);
                    float limit = Math.Max(originalWidth * WidthRatio, originalWidth + WidthExtra);
                    bool isLong = sheet.IsLong(r);

                    foreach (var language in settings.languages)
                    {
                        if (string.Equals(language.code, source, StringComparison.OrdinalIgnoreCase)) continue;

                        string text = sheet.Get(r, language.code);
                        if (text.Length == 0) continue;

                        if (!Slots(text).SetEquals(slots))
                            Add(sheet, r, $"{language.code}: 숫자 자리({{0}} 등)가 원문과 다릅니다");
                        if (Tags(text) != tags)
                            Add(sheet, r, $"{language.code}: 표시(<color> 등)가 원문과 다릅니다");
                        if (!isLong && Width(text) > limit + 0.01f)
                            Add(sheet, r, $"{language.code}: 원문보다 많이 깁니다({Width(text):0.#}칸 / 원문 {originalWidth:0.#}칸)");
                    }
                }

                if (!sheet.Table.pairCheck) continue;

                foreach (string key in keys)
                {
                    bool isDesc = key.EndsWith(Loc.DescSuffix, StringComparison.Ordinal);
                    string partner = isDesc ? key[..^Loc.DescSuffix.Length] : key + Loc.DescSuffix;
                    if (!keys.Contains(partner))
                        Add(sheet, RowOf(sheet, key), isDesc ? $"이름 줄({partner})이 없습니다" : $"설명 줄({partner})이 없습니다");
                }
            }

            return issues;

            void Add(LocSheet sheet, int row, string message) =>
                issues.Add(new Issue { Sheet = sheet, Row = row, Message = message });
        }

        /// <summary>언어마다 빈 칸 수(키가 있는 줄만, 원문이 빈 줄은 뺀다).</summary>
        public static Dictionary<string, int> EmptyCounts(LocSettings settings, List<LocSheet> sheets)
        {
            var counts = new Dictionary<string, int>();
            foreach (var language in settings.languages) counts[language.code] = 0;

            foreach (var sheet in sheets)
                for (int r = 1; r < sheet.RowCount; r++)
                {
                    string key = sheet.Key(r);
                    if (key.Length == 0 || key[0] == '#' || sheet.Get(r, settings.sourceLanguage).Length == 0) continue;

                    foreach (var language in settings.languages)
                        if (sheet.Get(r, language.code).Length == 0) counts[language.code]++;
                }

            return counts;
        }

        public static int RowOf(LocSheet sheet, string key)
        {
            for (int r = 1; r < sheet.RowCount; r++)
                if (sheet.Key(r) == key) return r;

            return -1;
        }

        private static bool RowHasText(LocSheet sheet, int row)
        {
            foreach (string cell in sheet.Csv.Rows[row])
                if (!string.IsNullOrWhiteSpace(cell)) return true;

            return false;
        }

        private static HashSet<string> Slots(string text)
        {
            var set = new HashSet<string>();
            foreach (Match match in SlotNumber.Matches(text)) set.Add(match.Groups[1].Value);
            return set;
        }

        private static string Tags(string text)
        {
            var names = new List<string>();
            foreach (Match match in TagName.Matches(text)) names.Add(match.Value.ToLowerInvariant());
            names.Sort(StringComparer.Ordinal);
            return string.Join(",", names);
        }
    }
}
