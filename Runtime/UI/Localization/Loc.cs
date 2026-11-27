using System;
using System.Collections.Generic;
using System.Globalization;
using TMPro;
using UnityEngine;
using Object = UnityEngine.Object;

namespace UnityTools.Localization
{
    /// <summary>
    /// 번역 글을 키로 꺼낸다. 처음 부를 때 <c>Resources/LocSettings</c>를 읽고 시작 언어를 정한다 —
    /// 저장해 둔 선택 → 기기 언어 → 대신 쓸 언어 순서다. 현재 언어 열만 메모리에 둔다.
    /// </summary>
    public static class Loc
    {
        public const string DescSuffix = ".Desc";
        public const string KeyColumn = "Key";
        public const string TypeColumn = "Type";
        public const string NoteColumn = "Note";
        public const string LongColumn = "Long";
        private const string ChoiceKey = "UnityTools.Loc.Language";

        /// <summary>언어가 바뀌면 온다. 번역 글자 부품은 여기 걸어 다시 그린다.</summary>
        public static event Action Changed;

        /// <summary>고른 언어를 어디서 읽을지. 게임이 자기 저장 데이터를 쓰려면 갈아 끼운다.</summary>
        public static Func<string> LoadChoice = () => PlayerPrefs.GetString(ChoiceKey, "");

        /// <summary>고른 언어를 어디에 둘지. <see cref="LoadChoice"/>와 짝으로 갈아 끼운다.</summary>
        public static Action<string> SaveChoice = code =>
        {
            PlayerPrefs.SetString(ChoiceKey, code);
            PlayerPrefs.Save();
        };

        private static LocSettings _settings;
        private static bool _loaded;
        private static string _current;
        private static readonly Dictionary<string, string> Texts = new(StringComparer.Ordinal);
        private static readonly Dictionary<string, string> Overrides = new(StringComparer.Ordinal);
        private static readonly HashSet<string> Warned = new(StringComparer.Ordinal);
        private static readonly Dictionary<TMP_FontAsset, List<TMP_FontAsset>> OriginalFallbacks = new();

        public static LocSettings Settings
        {
            get
            {
                if (_settings == null) _settings = Resources.Load<LocSettings>(LocSettings.ResourceName);
                return _settings;
            }
        }

        public static IReadOnlyList<LocLanguage> Languages =>
            Settings != null ? Settings.languages : Array.Empty<LocLanguage>();

        /// <summary>지금 언어 코드. 설정이 없으면 빈 글자.</summary>
        public static string Current
        {
            get
            {
                EnsureLoaded();
                return _current ?? "";
            }
        }

        public static void SetLanguage(string code)
        {
            EnsureLoaded();

            var language = Settings != null ? Settings.Find(code) : null;
            if (language == null)
            {
                WarnOnce("lang:" + code, $"[번역] 언어 목록에 없는 코드입니다: {code}");
                return;
            }

            _current = language.code;
            SaveChoice?.Invoke(_current);
            Load();
            ApplyFonts();
            RaiseChanged();
        }

        public static bool Has(string key)
        {
            EnsureLoaded();
            return key != null && Texts.ContainsKey(key);
        }

        public static string Get(string key)
        {
            EnsureLoaded();

            if (!string.IsNullOrEmpty(key) && Texts.TryGetValue(key, out var text)) return text;

            WarnOnce("key:" + key, Settings == null
                ? $"[번역] Resources/{LocSettings.ResourceName} 가 없어 '{key}' 를 못 찾았습니다."
                : $"[번역] 없는 키입니다: {key}");
            return $"[{key}]";
        }

        public static string Get(string key, params object[] args)
        {
            string text = Get(key);
            if (args == null || args.Length == 0 || !Texts.ContainsKey(key ?? "")) return text;

            try
            {
                return string.Format(CultureInfo.InvariantCulture, text, args);
            }
            catch (FormatException)
            {
                WarnOnce("format:" + key, $"[번역] '{key}' 의 숫자 자리가 넘긴 값과 맞지 않습니다: {text}");
                return text;
            }
        }

        /// <summary>이름 키 하나로 짝이 되는 설명(<c>키.Desc</c>)을 꺼낸다.</summary>
        public static string Desc(string key, params object[] args) => Get(key + DescSuffix, args);

        /// <summary>
        /// 묶음 하나에 바깥에서 받은 CSV 글을 덮는다(앱을 다시 내지 않고 번역을 고칠 때). 받은 CSV 에 있는 키의 글만
        /// 바뀌고 나머지는 그대로다. 묶음 이름은 CSV 파일 이름(확장자 빼고)이다. null 을 넘기면 원래 것으로 돌아간다.
        /// </summary>
        public static void Override(string tableName, string csvText)
        {
            if (csvText == null) Overrides.Remove(tableName);
            else Overrides[tableName] = csvText;

            if (!_loaded) return;

            Load();
            RaiseChanged();
        }

        /// <summary>번역 파일을 다시 읽는다. 에디터에서 CSV 를 고친 뒤 부른다.</summary>
        public static void Reload()
        {
            _settings = null;
            if (!_loaded) return;

            Load();
            RaiseChanged();
        }

        private static void EnsureLoaded()
        {
            if (_loaded) return;

            _loaded = true;
            _current = PickStart();
            Load();
            ApplyFonts();
        }

        private static string PickStart()
        {
            var settings = Settings;
            if (settings == null || settings.languages.Count == 0) return "";

            // 편집 화면에서는 기기·저장값과 상관없이 원문으로 보여 준다 — 프리팹을 고치는 사람이 보는 글이다.
            if (!Application.isPlaying && settings.Find(settings.sourceLanguage) != null) return settings.sourceLanguage;

            string saved = null;
            try { saved = LoadChoice?.Invoke(); }
            catch (Exception e) { Debug.LogException(e); }

            if (!string.IsNullOrEmpty(saved) && settings.Find(saved) != null) return settings.Find(saved).code;

            foreach (string code in DeviceCodes(Application.systemLanguage))
            {
                var match = settings.Find(code);
                if (match != null) return match.code;
            }

            if (settings.Find(settings.fallbackLanguage) != null) return settings.Find(settings.fallbackLanguage).code;

            return settings.languages[0].code;
        }

        private static IEnumerable<string> DeviceCodes(SystemLanguage language)
        {
            switch (language)
            {
                case SystemLanguage.ChineseSimplified:
                case SystemLanguage.Chinese:
                    return new[] { "zh-Hans", "zh-CN", "zh" };
                case SystemLanguage.ChineseTraditional:
                    return new[] { "zh-Hant", "zh-TW", "zh-HK" };
                case SystemLanguage.Korean: return new[] { "ko" };
                case SystemLanguage.English: return new[] { "en" };
                case SystemLanguage.Japanese: return new[] { "ja" };
                case SystemLanguage.German: return new[] { "de" };
                case SystemLanguage.Spanish: return new[] { "es" };
                case SystemLanguage.French: return new[] { "fr" };
                case SystemLanguage.Italian: return new[] { "it" };
                case SystemLanguage.Portuguese: return new[] { "pt", "pt-BR" };
                case SystemLanguage.Russian: return new[] { "ru" };
                case SystemLanguage.Thai: return new[] { "th" };
                case SystemLanguage.Vietnamese: return new[] { "vi" };
                case SystemLanguage.Indonesian: return new[] { "id" };
                case SystemLanguage.Turkish: return new[] { "tr" };
                case SystemLanguage.Arabic: return new[] { "ar" };
                case SystemLanguage.Dutch: return new[] { "nl" };
                case SystemLanguage.Polish: return new[] { "pl" };
                default: return Array.Empty<string>();
            }
        }

        private static void Load()
        {
            Texts.Clear();

            var settings = Settings;
            if (settings == null) return;

            foreach (var table in settings.tables)
            {
                if (table == null || table.csv == null) continue;

                string name = table.csv.name;
                LoadTable(name, LocCsv.Parse(table.csv.text), settings, false);
                if (Overrides.TryGetValue(name, out var replaced)) LoadTable(name, LocCsv.Parse(replaced), settings, true);
            }
        }

        // 덮는 CSV 는 고친 줄만 담아 보내도 된다 — 거기 있는 키의 지금 언어 칸만 본다. 빈 칸은 원래 글(원래 묶음의
        // 대신 쓸 언어 차례까지 거친 것)을 두고, 덮는 쪽의 다른 언어로 채우지 않는다.
        private static void LoadTable(string name, LocCsv csv, LocSettings settings, bool overlay)
        {
            if (csv.Rows.Count == 0) return;
            if (csv.Unclosed)
                WarnOnce($"unclosed:{name}:{overlay}", $"[번역] '{name}' 에 닫히지 않은 따옴표가 있어 그 뒤 줄이 한 칸으로 읽혔습니다.");

            var header = csv.Rows[0];
            int keyColumn = Math.Max(0, Column(header, KeyColumn));
            int current = Column(header, _current);
            int fallback = Column(header, settings.fallbackLanguage);
            int source = Column(header, settings.sourceLanguage);

            if (overlay)
            {
                if (current < 0) return;
                fallback = source = -1;
            }
            else if (current < 0)
                WarnOnce($"col:{name}:{_current}", $"[번역] '{name}' 에 '{_current}' 열이 없어 대신 쓸 언어로 보여 줍니다.");

            for (int r = 1; r < csv.Rows.Count; r++)
            {
                var row = csv.Rows[r];
                string key = Cell(row, keyColumn).Trim();
                if (key.Length == 0 || key[0] == '#') continue;

                string value = Cell(row, current);
                if (value.Length == 0) value = Cell(row, fallback);
                if (value.Length == 0) value = Cell(row, source);

                if (overlay)
                {
                    if (value.Length > 0) Texts[key] = value;
                }
                else if (!Texts.TryAdd(key, value))
                    WarnOnce($"dup:{key}", $"[번역] 키가 두 번 있습니다: {key} ('{name}' 의 것은 무시합니다)");
            }
        }

        public static int Column(List<string> header, string name)
        {
            if (string.IsNullOrEmpty(name)) return -1;

            for (int i = 0; i < header.Count; i++)
                if (string.Equals(header[i].Trim(), name, StringComparison.OrdinalIgnoreCase)) return i;

            return -1;
        }

        private static string Cell(List<string> row, int index) =>
            index >= 0 && index < row.Count && row[index] != null ? row[index] : "";

        // 기본 글꼴의 예비 글꼴 순서를 언어에 맞춘다 — 글자 부품의 글꼴·꾸밈은 그대로 두고, 한자처럼 여러 언어가
        // 같이 쓰는 글자의 모양만 그 언어 글꼴로 바뀐다.
        private static void ApplyFonts()
        {
            var settings = Settings;
            if (!Application.isPlaying || settings == null || settings.baseFonts.Count == 0) return;

            var language = settings.Find(_current);

            foreach (var font in settings.baseFonts)
            {
                if (font == null) continue;

                if (!OriginalFallbacks.TryGetValue(font, out var original))
                {
                    original = new List<TMP_FontAsset>(font.fallbackFontAssetTable ?? new List<TMP_FontAsset>());
                    OriginalFallbacks[font] = original;
                }

                var order = new List<TMP_FontAsset>();
                if (language != null)
                    foreach (var extra in language.fonts)
                        if (extra != null && extra != font && !order.Contains(extra)) order.Add(extra);

                foreach (var extra in original)
                    if (extra != null && !order.Contains(extra)) order.Add(extra);

                font.fallbackFontAssetTable = order;
            }

            foreach (var text in Object.FindObjectsByType<TMP_Text>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                text.SetAllDirty();
        }

        // 플레이 중 바꾼 예비 글꼴 순서는 글꼴 파일 자체에 들어 있어, 되돌리지 않으면 편집 화면과 저장 파일에 남는다.
        private static void RestoreFonts()
        {
            foreach (var pair in OriginalFallbacks)
                if (pair.Key != null) pair.Key.fallbackFontAssetTable = pair.Value;

            OriginalFallbacks.Clear();
        }

        private static void RaiseChanged()
        {
            if (Changed == null) return;

            foreach (Action receiver in Changed.GetInvocationList())
            {
                try { receiver(); }
                catch (Exception e) { Debug.LogException(e); }
            }
        }

        private static void WarnOnce(string id, string message)
        {
            if (Warned.Add(id)) Debug.LogWarning(message);
        }

        // 도메인 리로드를 끈 설정에서도 플레이마다 처음부터 시작한다.
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetState()
        {
            RestoreFonts();
            Changed = null;
            _settings = null;
            _loaded = false;
            _current = null;
            Texts.Clear();
            Overrides.Clear();
            Warned.Clear();
        }

#if UNITY_EDITOR
        [UnityEditor.InitializeOnLoadMethod]
        private static void WatchPlayMode()
        {
            UnityEditor.EditorApplication.playModeStateChanged += state =>
            {
                if (state != UnityEditor.PlayModeStateChange.ExitingPlayMode) return;

                RestoreFonts();
                Changed = null;
                _loaded = false;
                _current = null;
                Overrides.Clear();
            };
        }
#endif
    }
}
