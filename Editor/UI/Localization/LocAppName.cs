using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEngine;
using UnityTools.Localization;

namespace UnityTools.Editor.Localization
{
    /// <summary>
    /// 빌드할 때 홈 화면 앱 이름을 언어별로 넣는다(설정의 앱 이름 키). 번역이 없는 기기 언어는 대신 쓸 언어의 이름으로
    /// 보인다 — 그냥 두면 제품 이름(보통 원문 언어)으로 떨어진다.
    /// </summary>
    public static class LocAppName
    {
        public const string Tag = "[번역 앱 이름]";

        /// <summary>언어 코드 → 앱 이름(빈 칸 뺌)과, 기본으로 쓸 대신 쓸 언어의 이름.</summary>
        public static bool TryGetNames(out Dictionary<string, string> names, out string fallbackName)
        {
            names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            fallbackName = null;

            var settings = LocProject.FindSettings();
            if (settings == null || string.IsNullOrWhiteSpace(settings.appNameKey)) return false;

            foreach (var sheet in LocProject.LoadSheets(settings))
            {
                int row = LocProject.RowOf(sheet, settings.appNameKey.Trim());
                if (row < 0) continue;

                foreach (var language in settings.languages)
                {
                    string name = sheet.Get(row, language.code).Trim();
                    if (name.Length > 0) names[language.code] = name;
                }

                break;
            }

            if (names.Count == 0)
            {
                Debug.LogWarning($"{Tag} 앱 이름 키 '{settings.appNameKey}' 를 번역 파일에서 못 찾아 앱 이름을 바꾸지 않았습니다.");
                return false;
            }

            if (!names.TryGetValue(settings.fallbackLanguage, out fallbackName))
                names.TryGetValue(settings.sourceLanguage, out fallbackName);

            return true;
        }
    }

#if UNITY_ANDROID
    public class LocAndroidAppName : UnityEditor.Android.IPostGenerateGradleAndroidProject
    {
        public int callbackOrder => 100;

        // path 는 unityLibrary 모듈이다. 언어별 이름은 여기 넣고, 기본 이름은 런처 모듈 것이 이기므로 둘 다 바꾼다.
        public void OnPostGenerateGradleAndroidProject(string path)
        {
            if (!LocAppName.TryGetNames(out var names, out string fallbackName)) return;

            string res = Path.Combine(path, "src", "main", "res");
            int written = 0;

            foreach (var pair in names)
                foreach (string qualifier in Qualifiers(pair.Key))
                    if (Write(Path.Combine(res, "values-" + qualifier, "strings.xml"), pair.Value, true)) written++;

            int defaults = 0;
            if (!string.IsNullOrEmpty(fallbackName))
                foreach (string module in new[] { path, Path.Combine(path, "..", "launcher") })
                    if (Write(Path.Combine(module, "src", "main", "res", "values", "strings.xml"), fallbackName, false)) defaults++;

            Debug.Log($"{LocAppName.Tag} 안드로이드 — 언어별 {written}곳, 기본 이름 「{fallbackName}」 {defaults}곳");
        }

        // 안드로이드 자원 폴더 꼴: ko → ko, pt-BR → pt-rBR, zh-Hans → b+zh+Hans(+ 오래된 기기용 zh-rCN).
        private static IEnumerable<string> Qualifiers(string code)
        {
            string[] parts = code.Split('-');
            string language = parts[0].ToLowerInvariant();
            if (parts.Length == 1) return new[] { language };

            string second = parts[1];
            if (second.Length == 2) return new[] { $"{language}-r{second.ToUpperInvariant()}" };

            if (language == "zh" && second.Equals("Hans", StringComparison.OrdinalIgnoreCase))
                return new[] { "b+zh+Hans", "zh-rCN", "zh" };
            if (language == "zh" && second.Equals("Hant", StringComparison.OrdinalIgnoreCase))
                return new[] { "b+zh+Hant", "zh-rTW", "zh-rHK" };

            return new[] { $"b+{language}+{second}" };
        }

        private static readonly Regex AppName = new("(<string\\s+name=\"app_name\"[^>]*>)(.*?)(</string>)", RegexOptions.Singleline);

        private static bool Write(string file, string name, bool create)
        {
            string value = Escape(name);

            if (File.Exists(file))
            {
                string text = File.ReadAllText(file);
                if (AppName.IsMatch(text))
                    text = AppName.Replace(text, m => m.Groups[1].Value + value + m.Groups[3].Value, 1);
                else if (create && text.Contains("</resources>"))
                    text = text.Replace("</resources>", $"    <string name=\"app_name\">{value}</string>\n</resources>");
                else return false;

                File.WriteAllText(file, text, new UTF8Encoding(false));
                return true;
            }

            if (!create) return false;

            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file,
                $"<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<resources>\n    <string name=\"app_name\">{value}</string>\n</resources>\n",
                new UTF8Encoding(false));
            return true;
        }

        // 안드로이드 문자열은 XML 이스케이프에 더해 작은따옴표·큰따옴표 앞에 역슬래시가 있어야 빌드가 된다.
        private static string Escape(string name) =>
            name.Replace("\\", "\\\\").Replace("'", "\\'").Replace("\"", "\\\"")
                .Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");
    }
#endif

#if UNITY_IOS
    public class LocIosAppName : IPostprocessBuildWithReport
    {
        private const string Folder = "UnityToolsLocalization";

        public int callbackOrder => 100;

        public void OnPostprocessBuild(BuildReport report)
        {
            if (report.summary.platform != BuildTarget.iOS) return;
            if (!LocAppName.TryGetNames(out var names, out string fallbackName)) return;

            string root = report.summary.outputPath;

            var plist = new UnityEditor.iOS.Xcode.PlistDocument();
            string plistPath = Path.Combine(root, "Info.plist");
            plist.ReadFromFile(plistPath);
            if (!string.IsNullOrEmpty(fallbackName)) plist.root.SetString("CFBundleDisplayName", fallbackName);

            // 다른 플러그인이 넣은 언어는 두고 빠진 것만 더한다.
            var localizations = plist.root["CFBundleLocalizations"] as UnityEditor.iOS.Xcode.PlistElementArray
                                ?? plist.root.CreateArray("CFBundleLocalizations");
            var listed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var element in localizations.values)
                if (element is UnityEditor.iOS.Xcode.PlistElementString text) listed.Add(text.value);
            foreach (string code in names.Keys)
                if (listed.Add(code)) localizations.AddString(code);
            plist.WriteToFile(plistPath);

            var project = new UnityEditor.iOS.Xcode.PBXProject();
            string projectPath = UnityEditor.iOS.Xcode.PBXProject.GetPBXProjectPath(root);
            project.ReadFromFile(projectPath);
            string target = project.GetUnityMainTargetGuid();

            // 언어 폴더(ko.lproj …)를 통째로 앱에 넣는다. 유니티 Xcode 틀에는 테스트 대상용 InfoPlist.strings 묶음이
            // 이미 있어, 언어별 파일 묶음(AddLocaleVariantFile)으로 넣으면 그 묶음에 섞여 en 이 두 번 들어간다.
            foreach (var pair in names)
            {
                string folder = $"{Folder}/{pair.Key}.lproj";
                string full = Path.Combine(root, folder, "InfoPlist.strings");
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                File.WriteAllText(full, $"CFBundleDisplayName = \"{pair.Value.Replace("\\", "\\\\").Replace("\"", "\\\"")}\";\n",
                    new UTF8Encoding(false));

                if (project.FindFileGuidByProjectPath(folder) != null) continue;

                string guid = project.AddFolderReference(folder, folder, UnityEditor.iOS.Xcode.PBXSourceTree.Source);
                project.AddFileToBuild(target, guid);
            }

            project.WriteToFile(projectPath);
            Debug.Log($"{LocAppName.Tag} iOS — 언어 {names.Count}개, 기본 이름 「{fallbackName}」");
        }
    }
#endif
}
