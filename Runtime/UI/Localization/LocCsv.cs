using System.Collections.Generic;
using System.Text;

namespace UnityTools.Localization
{
    /// <summary>
    /// 엑셀·구글 시트가 쓰는 표준 CSV(RFC 4180)를 읽고 쓴다 — 칸 안의 쉼표·줄바꿈·따옴표를 그대로 담는다.
    /// 다시 쓸 때 원래 파일의 줄바꿈 꼴과 맨 앞 BOM 유무를 지킨다. 엑셀·시트가 쓴 파일은 고친 칸 말고는 그대로
    /// 나오고, 손으로 쓴 파일은 빈 줄·필요 없는 따옴표가 빠지는 정도로 바뀐다(내용은 같다).
    /// </summary>
    public sealed class LocCsv
    {
        public readonly List<List<string>> Rows = new();
        public bool HasBom = true;
        public string NewLine = "\r\n";

        /// <summary>따옴표가 닫히지 않은 채 파일이 끝났다 — 그 뒤 내용이 한 칸으로 삼켜졌으므로 저장하면 안 된다.</summary>
        public bool Unclosed;

        public static LocCsv Parse(string text)
        {
            var csv = new LocCsv();
            if (text == null) return csv;

            int i = 0;
            csv.HasBom = text.Length > 0 && text[0] == '﻿';
            if (csv.HasBom) i = 1;

            int firstBreak = text.IndexOf('\n', i);
            csv.NewLine = firstBreak > 0 && text[firstBreak - 1] == '\r' ? "\r\n" : "\n";

            var row = new List<string>();
            var cell = new StringBuilder();
            bool quoted = false;
            bool cellStarted = false;
            bool rowHasContent = false;

            for (; i < text.Length; i++)
            {
                char c = text[i];

                if (quoted)
                {
                    if (c == '"')
                    {
                        if (i + 1 < text.Length && text[i + 1] == '"') { cell.Append('"'); i++; }
                        else quoted = false;
                    }
                    else cell.Append(c);

                    continue;
                }

                switch (c)
                {
                    // 따옴표는 칸 맨 앞에서만 칸을 감싼다. 가운데 것(5" 화면)은 글자다.
                    case '"' when !cellStarted:
                        quoted = true;
                        cellStarted = true;
                        rowHasContent = true;
                        break;
                    case ',':
                        row.Add(cell.ToString());
                        cell.Clear();
                        cellStarted = false;
                        rowHasContent = true;
                        break;
                    case '\r':
                        break;
                    case '\n':
                        EndRow();
                        break;
                    default:
                        cell.Append(c);
                        cellStarted = true;
                        rowHasContent = true;
                        break;
                }
            }

            csv.Unclosed = quoted;
            EndRow();
            return csv;

            void EndRow()
            {
                if (rowHasContent || cell.Length > 0)
                {
                    row.Add(cell.ToString());
                    csv.Rows.Add(row);
                }

                row = new List<string>();
                cell.Clear();
                cellStarted = false;
                rowHasContent = false;
            }
        }

        public string Write()
        {
            var text = new StringBuilder();
            if (HasBom) text.Append('﻿');

            foreach (var row in Rows)
            {
                for (int c = 0; c < row.Count; c++)
                {
                    if (c > 0) text.Append(',');
                    AppendCell(text, row[c] ?? "");
                }

                text.Append(NewLine);
            }

            return text.ToString();
        }

        private static void AppendCell(StringBuilder text, string value)
        {
            if (value.IndexOfAny(new[] { ',', '"', '\n', '\r' }) < 0)
            {
                text.Append(value);
                return;
            }

            text.Append('"').Append(value.Replace("\"", "\"\"")).Append('"');
        }
    }
}
