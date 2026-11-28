using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Xml;

namespace Xilonen
{
    /// Dependency-free .xlsx writer/reader (Office Open XML, just the parts a playlist needs).
    static class Xlsx
    {
        public sealed class Sheet
        {
            public string Name = "Sheet1";
            public readonly List<object[]> Rows = new List<object[]>(); // string, double, or XlsxDuration
            public double[] Widths;
            public bool Header = true;
        }

        /// Cell value written as a duration (Excel time value with [m]:ss format).
        public struct Duration
        {
            public double Seconds;
            public Duration(double s) { Seconds = s; }
        }

        const string NsMain = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        const string NsRel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        const string NsPkgRel = "http://schemas.openxmlformats.org/package/2006/relationships";

        // ---------------------------------------------------------------- write

        public static void Write(string path, IList<Sheet> sheets)
        {
            if (sheets.Count == 0) throw new ArgumentException("No sheets");
            var names = new List<string>();
            foreach (var s in sheets) names.Add(UniqueName(SafeSheetName(s.Name), names));

            string tmp = path + ".tmp";
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                var ct = new StringBuilder();
                ct.Append("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
                ct.Append("<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\">");
                ct.Append("<Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/>");
                ct.Append("<Default Extension=\"xml\" ContentType=\"application/xml\"/>");
                ct.Append("<Override PartName=\"/xl/workbook.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml\"/>");
                ct.Append("<Override PartName=\"/xl/styles.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml\"/>");
                ct.Append("<Override PartName=\"/docProps/app.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.extended-properties+xml\"/>");
                for (int i = 0; i < sheets.Count; i++)
                    ct.Append("<Override PartName=\"/xl/worksheets/sheet" + (i + 1) + ".xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/>");
                ct.Append("</Types>");
                Put(zip, "[Content_Types].xml", ct.ToString());

                Put(zip, "_rels/.rels",
                    "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
                    "<Relationships xmlns=\"" + NsPkgRel + "\">" +
                    "<Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"xl/workbook.xml\"/>" +
                    "<Relationship Id=\"rId2\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/extended-properties\" Target=\"docProps/app.xml\"/>" +
                    "</Relationships>");

                Put(zip, "docProps/app.xml",
                    "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
                    "<Properties xmlns=\"http://schemas.openxmlformats.org/officeDocument/2006/extended-properties\"><Application>Xilonen</Application></Properties>");

                var wb = new StringBuilder();
                wb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
                wb.Append("<workbook xmlns=\"" + NsMain + "\" xmlns:r=\"" + NsRel + "\"><bookViews><workbookView/></bookViews><sheets>");
                for (int i = 0; i < sheets.Count; i++)
                    wb.Append("<sheet name=\"" + Esc(names[i]) + "\" sheetId=\"" + (i + 1) + "\" r:id=\"rId" + (i + 1) + "\"/>");
                wb.Append("</sheets><definedNames>");
                for (int i = 0; i < sheets.Count; i++)
                {
                    var s = sheets[i];
                    if (!s.Header || s.Rows.Count == 0) continue;
                    int cols = s.Rows[0].Length;
                    wb.Append("<definedName name=\"_xlnm._FilterDatabase\" localSheetId=\"" + i + "\" hidden=\"1\">'" + Esc(names[i].Replace("'", "''")) + "'!$A$1:$" +
                              ColName(cols - 1) + "$" + s.Rows.Count + "</definedName>");
                }
                wb.Append("</definedNames></workbook>");
                Put(zip, "xl/workbook.xml", wb.ToString().Replace("<definedNames></definedNames>", ""));

                var rels = new StringBuilder();
                rels.Append("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><Relationships xmlns=\"" + NsPkgRel + "\">");
                for (int i = 0; i < sheets.Count; i++)
                    rels.Append("<Relationship Id=\"rId" + (i + 1) + "\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" Target=\"worksheets/sheet" + (i + 1) + ".xml\"/>");
                rels.Append("<Relationship Id=\"rId" + (sheets.Count + 1) + "\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles\" Target=\"styles.xml\"/>");
                rels.Append("</Relationships>");
                Put(zip, "xl/_rels/workbook.xml.rels", rels.ToString());

                Put(zip, "xl/styles.xml",
                    "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
                    "<styleSheet xmlns=\"" + NsMain + "\">" +
                    "<numFmts count=\"1\"><numFmt numFmtId=\"164\" formatCode=\"[m]:ss\"/></numFmts>" +
                    "<fonts count=\"2\"><font><sz val=\"11\"/><name val=\"Calibri\"/><family val=\"2\"/></font>" +
                    "<font><b/><sz val=\"11\"/><color rgb=\"FFFFFFFF\"/><name val=\"Calibri\"/><family val=\"2\"/></font></fonts>" +
                    "<fills count=\"3\"><fill><patternFill patternType=\"none\"/></fill><fill><patternFill patternType=\"gray125\"/></fill>" +
                    "<fill><patternFill patternType=\"solid\"><fgColor rgb=\"FF1F1D22\"/><bgColor indexed=\"64\"/></patternFill></fill></fills>" +
                    "<borders count=\"2\"><border><left/><right/><top/><bottom/><diagonal/></border>" +
                    "<border><left/><right/><top/><bottom style=\"medium\"><color rgb=\"FFF08A24\"/></bottom><diagonal/></border></borders>" +
                    "<cellStyleXfs count=\"1\"><xf numFmtId=\"0\" fontId=\"0\" fillId=\"0\" borderId=\"0\"/></cellStyleXfs>" +
                    "<cellXfs count=\"3\"><xf numFmtId=\"0\" fontId=\"0\" fillId=\"0\" borderId=\"0\" xfId=\"0\"/>" +
                    "<xf numFmtId=\"0\" fontId=\"1\" fillId=\"2\" borderId=\"1\" xfId=\"0\" applyFont=\"1\" applyFill=\"1\" applyBorder=\"1\"/>" +
                    "<xf numFmtId=\"164\" fontId=\"0\" fillId=\"0\" borderId=\"0\" xfId=\"0\" applyNumberFormat=\"1\"/></cellXfs>" +
                    "<cellStyles count=\"1\"><cellStyle name=\"Normal\" xfId=\"0\" builtinId=\"0\"/></cellStyles>" +
                    "</styleSheet>");

                for (int i = 0; i < sheets.Count; i++)
                {
                    var entry = zip.CreateEntry("xl/worksheets/sheet" + (i + 1) + ".xml", CompressionLevel.Optimal);
                    using (var w = new StreamWriter(entry.Open(), new UTF8Encoding(false), 65536))
                        WriteSheet(w, sheets[i]);
                }
            }
            if (File.Exists(path)) File.Delete(path);
            File.Move(tmp, path);
        }

        static void WriteSheet(TextWriter w, Sheet s)
        {
            w.Write("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
            w.Write("<worksheet xmlns=\"" + NsMain + "\" xmlns:r=\"" + NsRel + "\">");
            int cols = s.Rows.Count > 0 ? s.Rows[0].Length : 1;
            if (s.Rows.Count > 0) w.Write("<dimension ref=\"A1:" + ColName(cols - 1) + s.Rows.Count + "\"/>");
            w.Write("<sheetViews><sheetView workbookViewId=\"0\"" + (s.Header ? ">" : "/>"));
            if (s.Header) w.Write("<pane ySplit=\"1\" topLeftCell=\"A2\" activePane=\"bottomLeft\" state=\"frozen\"/><selection pane=\"bottomLeft\"/></sheetView>");
            w.Write("</sheetViews><sheetFormatPr defaultRowHeight=\"15\"/>");
            if (s.Widths != null)
            {
                w.Write("<cols>");
                for (int c = 0; c < s.Widths.Length; c++)
                    w.Write("<col min=\"" + (c + 1) + "\" max=\"" + (c + 1) + "\" width=\"" + s.Widths[c].ToString("0.##", CultureInfo.InvariantCulture) + "\" customWidth=\"1\"/>");
                w.Write("</cols>");
            }
            w.Write("<sheetData>");
            for (int r = 0; r < s.Rows.Count; r++)
            {
                var row = s.Rows[r];
                w.Write("<row r=\"" + (r + 1) + "\">");
                for (int c = 0; c < row.Length; c++)
                {
                    object v = row[c];
                    if (v == null) continue;
                    string refName = ColName(c) + (r + 1);
                    int style = s.Header && r == 0 ? 1 : 0;
                    if (v is Duration d)
                    {
                        if (d.Seconds <= 0) continue;
                        w.Write("<c r=\"" + refName + "\" s=\"2\"><v>" + (d.Seconds / 86400.0).ToString("R", CultureInfo.InvariantCulture) + "</v></c>");
                    }
                    else if (v is double || v is int || v is long)
                    {
                        double num = Convert.ToDouble(v, CultureInfo.InvariantCulture);
                        w.Write("<c r=\"" + refName + "\"" + (style != 0 ? " s=\"" + style + "\"" : "") + "><v>" + num.ToString("R", CultureInfo.InvariantCulture) + "</v></c>");
                    }
                    else
                    {
                        string str = Clean(v.ToString());
                        if (str.Length == 0 && style == 0) continue;
                        if (str.Length > 32767) str = str.Substring(0, 32767);
                        bool keepSpace = str.Length > 0 && (char.IsWhiteSpace(str[0]) || char.IsWhiteSpace(str[str.Length - 1]));
                        w.Write("<c r=\"" + refName + "\" t=\"inlineStr\"" + (style != 0 ? " s=\"" + style + "\"" : "") + "><is><t" +
                                (keepSpace ? " xml:space=\"preserve\"" : "") + ">" + Esc(str) + "</t></is></c>");
                    }
                }
                w.Write("</row>");
            }
            w.Write("</sheetData>");
            if (s.Header && s.Rows.Count > 0) w.Write("<autoFilter ref=\"A1:" + ColName(cols - 1) + s.Rows.Count + "\"/>");
            w.Write("<pageMargins left=\"0.7\" right=\"0.7\" top=\"0.75\" bottom=\"0.75\" header=\"0.3\" footer=\"0.3\"/>");
            w.Write("</worksheet>");
        }

        static void Put(ZipArchive zip, string name, string content)
        {
            var e = zip.CreateEntry(name, CompressionLevel.Optimal);
            using (var w = new StreamWriter(e.Open(), new UTF8Encoding(false))) w.Write(content);
        }

        public static string ColName(int c)
        {
            string s = "";
            c++;
            while (c > 0) { int m = (c - 1) % 26; s = (char)('A' + m) + s; c = (c - 1) / 26; }
            return s;
        }

        static string SafeSheetName(string n)
        {
            var sb = new StringBuilder();
            foreach (char ch in n ?? "") if (":\\/?*[]".IndexOf(ch) < 0 && ch >= 0x20) sb.Append(ch);
            string r = sb.ToString().Trim().Trim('\'');
            if (r.Length == 0) r = "Playlist";
            if (r.Length > 31) r = r.Substring(0, 31);
            return r;
        }

        static string UniqueName(string n, List<string> used)
        {
            string r = n;
            int k = 2;
            while (used.Exists(u => string.Equals(u, r, StringComparison.OrdinalIgnoreCase)))
            {
                string suffix = " (" + k++ + ")";
                r = (n.Length + suffix.Length > 31 ? n.Substring(0, 31 - suffix.Length) : n) + suffix;
            }
            return r;
        }

        static string Clean(string s)
        {
            if (s == null) return "";
            StringBuilder sb = null;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                bool ok = c == '\t' || c == '\n' || c == '\r' || (c >= 0x20 && c <= 0xD7FF) || (c >= 0xE000 && c <= 0xFFFD) || char.IsSurrogate(c);
                if (!ok) { if (sb == null) sb = new StringBuilder(s, 0, i, s.Length); continue; }
                if (sb != null) sb.Append(c);
            }
            return sb != null ? sb.ToString() : s;
        }

        static string Esc(string s)
        {
            return s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");
        }

        // ---------------------------------------------------------------- read

        /// Returns each sheet as (name, rows of cell text). Numbers come back in invariant culture.
        public static List<KeyValuePair<string, List<string[]>>> Read(string path)
        {
            var result = new List<KeyValuePair<string, List<string[]>>>();
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Read))
            {
                var shared = new List<string>();
                var sst = Find(zip, "xl/sharedStrings.xml");
                if (sst != null) using (var s = sst.Open()) ReadShared(s, shared);

                // workbook: sheet names -> relationship ids -> part names
                var sheets = new List<KeyValuePair<string, string>>();
                var wb = Find(zip, "xl/workbook.xml") ?? throw new InvalidDataException("Not an .xlsx workbook");
                using (var s = wb.Open())
                using (var r = XmlReader.Create(s, new XmlReaderSettings { IgnoreComments = true, IgnoreWhitespace = true, DtdProcessing = DtdProcessing.Prohibit }))
                    while (r.Read())
                        if (r.NodeType == XmlNodeType.Element && r.LocalName == "sheet")
                            sheets.Add(new KeyValuePair<string, string>(r.GetAttribute("name") ?? "Sheet", r.GetAttribute("id", NsRel) ?? ""));

                var targets = new Dictionary<string, string>();
                var rels = Find(zip, "xl/_rels/workbook.xml.rels");
                if (rels != null)
                    using (var s = rels.Open())
                    using (var r = XmlReader.Create(s, new XmlReaderSettings { IgnoreComments = true, DtdProcessing = DtdProcessing.Prohibit }))
                        while (r.Read())
                            if (r.NodeType == XmlNodeType.Element && r.LocalName == "Relationship")
                                targets[r.GetAttribute("Id") ?? ""] = r.GetAttribute("Target") ?? "";

                int idx = 0;
                foreach (var sh in sheets)
                {
                    idx++;
                    string target;
                    string part = targets.TryGetValue(sh.Value, out target) ? target : "worksheets/sheet" + idx + ".xml";
                    part = part.StartsWith("/") ? part.Substring(1) : "xl/" + part;
                    var e = Find(zip, part);
                    if (e == null) continue;
                    using (var s = e.Open()) result.Add(new KeyValuePair<string, List<string[]>>(sh.Key, ReadSheet(s, shared)));
                }
            }
            return result;
        }

        static ZipArchiveEntry Find(ZipArchive zip, string name)
        {
            var e = zip.GetEntry(name);
            if (e != null) return e;
            foreach (var x in zip.Entries) if (string.Equals(x.FullName, name, StringComparison.OrdinalIgnoreCase)) return x;
            return null;
        }

        // Both readers advance explicitly: ReadElementContentAsString() already moves past the end tag,
        // so a plain while (r.Read()) loop would skip the node that follows it (e.g. </si> or </c>).

        static void ReadShared(Stream s, List<string> shared)
        {
            using (var r = XmlReader.Create(s, new XmlReaderSettings { IgnoreComments = true, DtdProcessing = DtdProcessing.Prohibit }))
            {
                StringBuilder cur = null;
                int phoneticDepth = 0;
                r.Read();
                while (!r.EOF)
                {
                    if (r.NodeType == XmlNodeType.Element)
                    {
                        string n = r.LocalName;
                        if (n == "t" && cur != null && phoneticDepth == 0 && !r.IsEmptyElement) { cur.Append(r.ReadElementContentAsString()); continue; }
                        if (n == "si") { cur = new StringBuilder(); if (r.IsEmptyElement) { shared.Add(""); cur = null; } }
                        else if (n == "rPh" && !r.IsEmptyElement) phoneticDepth++;
                    }
                    else if (r.NodeType == XmlNodeType.EndElement)
                    {
                        if (r.LocalName == "si") { shared.Add(cur != null ? cur.ToString() : ""); cur = null; }
                        else if (r.LocalName == "rPh" && phoneticDepth > 0) phoneticDepth--;
                    }
                    r.Read();
                }
            }
        }

        static List<string[]> ReadSheet(Stream s, List<string> shared)
        {
            var rows = new List<string[]>();
            using (var r = XmlReader.Create(s, new XmlReaderSettings { IgnoreComments = true, DtdProcessing = DtdProcessing.Prohibit }))
            {
                List<string> row = null;
                int rowNum = 0;
                string cellType = null;
                int cellCol = -1;
                string cellValue = null;
                r.Read();
                while (!r.EOF)
                {
                    if (r.NodeType == XmlNodeType.Element)
                    {
                        switch (r.LocalName)
                        {
                            case "row":
                                int rn;
                                string ra = r.GetAttribute("r");
                                rowNum = ra != null && int.TryParse(ra, out rn) ? rn : rowNum + 1;
                                while (rows.Count < rowNum - 1) rows.Add(new string[0]); // keep row positions
                                row = new List<string>();
                                if (r.IsEmptyElement) { rows.Add(row.ToArray()); row = null; }
                                break;
                            case "c":
                                cellType = r.GetAttribute("t");
                                string cr = r.GetAttribute("r");
                                cellCol = cr != null ? ColIndex(cr) : (row != null ? row.Count : 0);
                                cellValue = null;
                                if (r.IsEmptyElement) cellCol = -1;
                                break;
                            case "v":
                                if (!r.IsEmptyElement) { cellValue = r.ReadElementContentAsString(); continue; }
                                break;
                            case "t": // inline string (<is><t>), possibly several rich-text runs
                                if (!r.IsEmptyElement) { cellValue = (cellValue ?? "") + r.ReadElementContentAsString(); continue; }
                                break;
                            case "rPh":
                                if (!r.IsEmptyElement) { r.Skip(); continue; } // phonetic hints are not cell text
                                break;
                        }
                    }
                    else if (r.NodeType == XmlNodeType.EndElement)
                    {
                        if (r.LocalName == "c") Commit(row, ref cellCol, cellType, cellValue, shared);
                        else if (r.LocalName == "row" && row != null) { rows.Add(row.ToArray()); row = null; }
                    }
                    r.Read();
                }
            }
            return rows;
        }

        static void Commit(List<string> row, ref int col, string type, string value, List<string> shared)
        {
            if (row == null || col < 0) { col = -1; return; }
            string text = value ?? "";
            if (type == "s")
            {
                int si;
                text = int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out si) && si >= 0 && si < shared.Count ? shared[si] : "";
            }
            else if (type == "b") text = text == "1" ? "TRUE" : "FALSE";
            while (row.Count < col) row.Add("");
            if (row.Count == col) row.Add(text); else row[col] = text;
            col = -1;
        }

        static int ColIndex(string cellRef)
        {
            int c = 0;
            foreach (char ch in cellRef)
            {
                if (ch >= 'A' && ch <= 'Z') c = c * 26 + (ch - 'A' + 1);
                else if (ch >= 'a' && ch <= 'z') c = c * 26 + (ch - 'a' + 1);
                else break;
            }
            return c - 1;
        }
    }
}
