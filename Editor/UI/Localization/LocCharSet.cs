using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEditor;
using UnityEngine;
using UnityTools.Localization;

namespace UnityTools.Editor.Localization
{
    /// <summary>
    /// 번역에 쓰인 글자를 언어마다 모아 파일로 낸다 — TMP 폰트를 만들 때 "Characters from File"로 넣으면 빠진 글자가
    /// 네모로 나오는 일을 막는다. 영문·숫자·기본 기호는 늘 넣는다.
    /// </summary>
    public static class LocCharSet
    {
        public const string Folder = LocProject.DefaultFolder + "/Characters";

        public static void Export(LocSettings settings, List<LocSheet> sheets)
        {
            Directory.CreateDirectory(Folder);
            var all = new SortedSet<int>();
            var summary = new StringBuilder("[번역] 글자 모음 —");

            foreach (var language in settings.languages)
            {
                var points = new SortedSet<int>();
                for (int c = ' '; c <= '~'; c++) points.Add(c);

                foreach (var sheet in sheets)
                    for (int r = 1; r < sheet.RowCount; r++)
                        AddPoints(points, sheet.Get(r, language.code));

                all.UnionWith(points);
                Write($"{Folder}/{language.code}.txt", points);
                summary.Append($" {language.code} {points.Count}자");
            }

            Write($"{Folder}/all.txt", all);
            Debug.Log($"{summary} · 전부 {all.Count}자 → {Folder}");
        }

        // 이모지처럼 두 칸(서로게이트 쌍)으로 저장되는 글자를 한 글자로 센다 — 따로 정렬하면 깨진다.
        private static void AddPoints(SortedSet<int> points, string text)
        {
            for (int i = 0; i < text.Length; i++)
            {
                if (char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
                {
                    points.Add(char.ConvertToUtf32(text[i], text[i + 1]));
                    i++;
                }
                else if (!char.IsControl(text[i]) && !char.IsSurrogate(text[i])) points.Add(text[i]);
            }
        }

        private static void Write(string path, IEnumerable<int> points)
        {
            var text = new StringBuilder();
            foreach (int point in points) text.Append(char.ConvertFromUtf32(point));
            File.WriteAllText(path, text.ToString(), new UTF8Encoding(false));
            // 전체 Refresh 는 밖에서 고친 스크립트까지 읽어 컴파일을 건다 — 쓴 파일만 읽힌다.
            AssetDatabase.ImportAsset(path);
        }
    }
}
