using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace BRCDAQdemo.Core
{
    public static class XlsxResultWriter
    {
        public static void AppendResult(string path, string dataName, string result, string score)
        {
            var rows = File.Exists(path) ? ReadRows(path) : new List<string[]>();
            if (rows.Count == 0)
                rows.Add(new[] { "数据名字", "判断结果", "模型分数" });
            else if (rows[0].Length < 3)
                rows[0] = new[] { "数据名字", "判断结果", "模型分数" };

            rows.Add(new[] { dataName ?? string.Empty, result ?? string.Empty, score ?? string.Empty });
            WriteWorkbook(path, rows);
        }

        private static List<string[]> ReadRows(string path)
        {
            var rows = new List<string[]>();
            try
            {
                using (var archive = ZipFile.OpenRead(path))
                {
                    var entry = archive.GetEntry("xl/worksheets/sheet1.xml");
                    if (entry == null)
                        return rows;

                    using (var stream = entry.Open())
                    using (var reader = new StreamReader(stream, Encoding.UTF8))
                    {
                        string xml = reader.ReadToEnd();
                        foreach (Match rowMatch in Regex.Matches(xml, "<row[^>]*>(.*?)</row>", RegexOptions.Singleline))
                        {
                            var cells = new List<string>();
                            foreach (Match cellMatch in Regex.Matches(rowMatch.Groups[1].Value, "<t[^>]*>(.*?)</t>", RegexOptions.Singleline))
                                cells.Add(XmlDecode(cellMatch.Groups[1].Value));

                            if (cells.Count > 0)
                                rows.Add(cells.ToArray());
                        }
                    }
                }
            }
            catch
            {
                rows.Clear();
            }

            return rows;
        }

        private static void WriteWorkbook(string path, IReadOnlyList<string[]> rows)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            string tempPath = path + ".tmp";
            if (File.Exists(tempPath))
                File.Delete(tempPath);

            using (var archive = ZipFile.Open(tempPath, ZipArchiveMode.Create))
            {
                AddText(archive, "[Content_Types].xml", ContentTypesXml);
                AddText(archive, "_rels/.rels", RelsXml);
                AddText(archive, "xl/workbook.xml", WorkbookXml);
                AddText(archive, "xl/_rels/workbook.xml.rels", WorkbookRelsXml);
                AddText(archive, "xl/styles.xml", StylesXml);
                AddText(archive, "xl/worksheets/sheet1.xml", BuildSheetXml(rows));
            }

            if (File.Exists(path))
                File.Delete(path);

            File.Move(tempPath, path);
        }

        private static void AddText(ZipArchive archive, string name, string text)
        {
            var entry = archive.CreateEntry(name, CompressionLevel.Optimal);
            using (var stream = entry.Open())
            using (var writer = new StreamWriter(stream, Encoding.UTF8))
                writer.Write(text);
        }

        private static string BuildSheetXml(IReadOnlyList<string[]> rows)
        {
            var builder = new StringBuilder();
            builder.Append("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
            builder.Append("<worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\">");
            builder.Append("<cols><col min=\"1\" max=\"1\" width=\"42\" customWidth=\"1\"/><col min=\"2\" max=\"2\" width=\"14\" customWidth=\"1\"/><col min=\"3\" max=\"3\" width=\"18\" customWidth=\"1\"/></cols>");
            builder.Append("<sheetData>");

            for (int r = 0; r < rows.Count; r++)
            {
                builder.Append("<row r=\"").Append(r + 1).Append("\">");
                for (int c = 0; c < rows[r].Length; c++)
                {
                    builder.Append("<c r=\"").Append(ColumnName(c + 1)).Append(r + 1).Append("\" t=\"inlineStr\"><is><t>");
                    builder.Append(XmlEncode(rows[r][c]));
                    builder.Append("</t></is></c>");
                }
                builder.Append("</row>");
            }

            builder.Append("</sheetData></worksheet>");
            return builder.ToString();
        }

        private static string ColumnName(int column)
        {
            var chars = new Stack<char>();
            while (column > 0)
            {
                column--;
                chars.Push((char)('A' + column % 26));
                column /= 26;
            }

            return new string(chars.ToArray());
        }

        private static string XmlEncode(string value)
        {
            return (value ?? string.Empty)
                .Replace("&", "&amp;")
                .Replace("<", "&lt;")
                .Replace(">", "&gt;")
                .Replace("\"", "&quot;")
                .Replace("'", "&apos;");
        }

        private static string XmlDecode(string value)
        {
            return (value ?? string.Empty)
                .Replace("&apos;", "'")
                .Replace("&quot;", "\"")
                .Replace("&gt;", ">")
                .Replace("&lt;", "<")
                .Replace("&amp;", "&");
        }

        private const string ContentTypesXml =
            "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
            "<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\">" +
            "<Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/>" +
            "<Default Extension=\"xml\" ContentType=\"application/xml\"/>" +
            "<Override PartName=\"/xl/workbook.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml\"/>" +
            "<Override PartName=\"/xl/worksheets/sheet1.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/>" +
            "<Override PartName=\"/xl/styles.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml\"/>" +
            "</Types>";

        private const string RelsXml =
            "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
            "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">" +
            "<Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"xl/workbook.xml\"/>" +
            "</Relationships>";

        private const string WorkbookXml =
            "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
            "<workbook xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\">" +
            "<sheets><sheet name=\"推理结果\" sheetId=\"1\" r:id=\"rId1\"/></sheets>" +
            "</workbook>";

        private const string WorkbookRelsXml =
            "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
            "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">" +
            "<Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" Target=\"worksheets/sheet1.xml\"/>" +
            "<Relationship Id=\"rId2\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles\" Target=\"styles.xml\"/>" +
            "</Relationships>";

        private const string StylesXml =
            "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
            "<styleSheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\">" +
            "<fonts count=\"1\"><font><sz val=\"11\"/><name val=\"Calibri\"/></font></fonts>" +
            "<fills count=\"1\"><fill><patternFill patternType=\"none\"/></fill></fills>" +
            "<borders count=\"1\"><border/></borders>" +
            "<cellStyleXfs count=\"1\"><xf numFmtId=\"0\" fontId=\"0\" fillId=\"0\" borderId=\"0\"/></cellStyleXfs>" +
            "<cellXfs count=\"1\"><xf numFmtId=\"0\" fontId=\"0\" fillId=\"0\" borderId=\"0\" xfId=\"0\"/></cellXfs>" +
            "</styleSheet>";
    }
}
