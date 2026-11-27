using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEditor;
using UnityEngine;
using UnityTools.Localization;

namespace UnityTools.Editor.Localization
{
    /// <summary>
    /// 키 이름 목록 파일(<c>L.cs</c>)을 만든다 — <c>Loc.Get(L.Skill_Fire)</c>처럼 쓰면 오타가 컴파일 오류로 잡힌다.
    /// 설명 줄(<c>키.Desc</c>)은 넣지 않는다. 이름 키로 <c>Loc.Desc</c>를 부르면 된다.
    /// </summary>
    public static class LocKeys
    {
        public const string FilePath = LocProject.DefaultFolder + "/L.cs";

        public static void Generate(LocSettings settings, List<LocSheet> sheets)
        {
            var names = new Dictionary<string, string>();
            var text = new StringBuilder();

            text.AppendLine("// 번역 창이 저장할 때 만든다. 손으로 고치면 다음 저장 때 사라진다.");
            text.AppendLine("namespace UnityTools.Localization");
            text.AppendLine("{");
            text.AppendLine("    public static class L");
            text.AppendLine("    {");

            foreach (var sheet in sheets)
                for (int r = 1; r < sheet.RowCount; r++)
                {
                    string key = sheet.Key(r);
                    if (key.Length == 0 || key[0] == '#' || key.EndsWith(Loc.DescSuffix)) continue;

                    string name = Identifier(key);
                    if (names.TryGetValue(name, out string other))
                    {
                        if (other != key)
                            Debug.LogWarning($"[번역] 키 '{key}' 와 '{other}' 가 같은 이름({name})이 되어 뒤의 것은 L 에 넣지 않았습니다.");
                        continue;
                    }

                    names[name] = key;
                    text.AppendLine($"        public const string {name} = \"{key.Replace("\\", "\\\\").Replace("\"", "\\\"")}\";");
                }

            text.AppendLine("    }");
            text.AppendLine("}");

            string content = text.ToString();
            if (File.Exists(FilePath) && File.ReadAllText(FilePath) == content) return;

            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, content, new UTF8Encoding(false));
            AssetDatabase.ImportAsset(FilePath);
        }

        // C# 예약어. 이 이름이 그대로 나오면 L.cs 가 컴파일되지 않아 프로젝트 전체가 멈춘다.
        private static readonly HashSet<string> Keywords = new()
        {
            "abstract", "as", "base", "bool", "break", "byte", "case", "catch", "char", "checked", "class", "const",
            "continue", "decimal", "default", "delegate", "do", "double", "else", "enum", "event", "explicit", "extern",
            "false", "finally", "fixed", "float", "for", "foreach", "goto", "if", "implicit", "in", "int", "interface",
            "internal", "is", "lock", "long", "namespace", "new", "null", "object", "operator", "out", "override",
            "params", "private", "protected", "public", "readonly", "ref", "return", "sbyte", "sealed", "short",
            "sizeof", "stackalloc", "static", "string", "struct", "switch", "this", "throw", "true", "try", "typeof",
            "uint", "ulong", "unchecked", "unsafe", "ushort", "using", "virtual", "void", "volatile", "while",
        };

        private static string Identifier(string key)
        {
            var name = new StringBuilder();
            foreach (char c in key) name.Append(char.IsLetterOrDigit(c) || c == '_' ? c : '_');
            if (name.Length == 0 || char.IsDigit(name[0])) name.Insert(0, '_');

            string result = name.ToString();
            if (Keywords.Contains(result)) return "@" + result;
            return result == "L" ? "L_" : result; // 클래스 이름과 같은 멤버는 컴파일 오류다
        }
    }
}
