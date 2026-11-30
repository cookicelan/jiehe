using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace BRCDAQdemo.Core
{
    public static class XlsxResultWriter
    {
        private static readonly string[] Headers =
        {
            "数据名字",
            "原始标签",
            "电机型号",
            "产线",
            "电机系列",
            "综合指标分类判定",
            "综合指标分类分数",
            "目标检测判定",
            "目标检测正转判定",
            "目标检测反转判定",
            "总判定",
            "人工复判"
        };

        private static readonly string[] HistoricalInferenceHeaders =
        {
            "电机样本",
            "原本标签",
            "电机型号",
            "产线",
            "电机系列",
            "推理结果",
            "使用模型"
        };

        public sealed class HistoricalInferenceResultRow
        {
            public string DataName { get; set; } = string.Empty;
            public string OriginalLabel { get; set; } = string.Empty;
            public string MotorModel { get; set; } = string.Empty;
            public string ProductionLine { get; set; } = string.Empty;
            public string MotorSeries { get; set; } = string.Empty;
            public string InferenceResult { get; set; } = string.Empty;
            public string ModelName { get; set; } = string.Empty;
        }

        public static void WriteHistoricalInferenceResults(string path, IEnumerable<HistoricalInferenceResultRow> resultRows)
        {
            var rows = new List<string[]> { HistoricalInferenceHeaders.ToArray() };
            foreach (HistoricalInferenceResultRow row in resultRows ?? Enumerable.Empty<HistoricalInferenceResultRow>())
            {
                rows.Add(new[]
                {
                    row.DataName ?? string.Empty,
                    row.OriginalLabel ?? string.Empty,
                    row.MotorModel ?? string.Empty,
                    row.ProductionLine ?? string.Empty,
                    row.MotorSeries ?? string.Empty,
                    row.InferenceResult ?? string.Empty,
                    row.ModelName ?? string.Empty
                });
            }

            WriteWorkbook(path, rows);
        }

        public static void AppendResult(
            string path,
            string dataName,
            string originalLabel,
            string motorModel,
            string productionLine,
            string motorSeries,
            string ruleResult,
            string modelResult,
            string modelScore,
            string impactResult = "未记录",
            string impactForward = "未记录",
            string impactReverse = "未记录")
        {
            var rows = NormalizeRows(File.Exists(path) ? ReadRows(path) : new List<string[]>());
            string normalizedRule = NormalizeRuleDecision(ruleResult);
            string normalizedModel = NormalizeModelDecision(modelResult);
            rows.Add(new[]
            {
                dataName ?? string.Empty,
                NormalizeLabel(originalLabel, dataName),
                motorModel ?? string.Empty,
                productionLine ?? string.Empty,
                motorSeries ?? string.Empty,
                normalizedModel,
                modelScore ?? string.Empty,
                NormalizeImpactDecision(impactResult),
                NormalizeImpactDecision(impactForward),
                NormalizeImpactDecision(impactReverse),
                BuildOverallDecision(BuildOverallDecision(normalizedRule, normalizedModel), NormalizeImpactDecision(impactResult)),
                string.Empty
            });
            WriteWorkbook(path, rows);
        }

        public static bool SetManualReview(string path, string dataName, string reviewValue)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                return false;

            var rows = NormalizeRows(ReadRows(path));
            if (rows.Count <= 1)
                return false;

            string normalizedReview = NormalizeReviewValue(reviewValue);
            string targetName = (dataName ?? string.Empty).Trim();
            int targetRowIndex = -1;

            if (!string.IsNullOrWhiteSpace(targetName))
            {
                for (int i = rows.Count - 1; i >= 1; i--)
                {
                    if (string.Equals(GetCell(rows[i], 0).Trim(), targetName, StringComparison.OrdinalIgnoreCase))
                    {
                        targetRowIndex = i;
                        break;
                    }
                }
            }

            if (targetRowIndex < 0)
                targetRowIndex = rows.Count - 1;

            string[] row = EnsureLength(rows[targetRowIndex], Headers.Length);
            row[Headers.Length - 1] = normalizedReview;
            rows[targetRowIndex] = row;
            WriteWorkbook(path, rows);
            return true;
        }

        private static List<string[]> NormalizeRows(List<string[]> rows)
        {
            var normalized = new List<string[]> { Headers.ToArray() };

            if (rows.Count == 0)
                return normalized;

            Dictionary<string, int> headerMap = BuildHeaderMap(rows[0]);
            bool hasKnownHeaders = headerMap.Count > 0;
            foreach (string[] row in rows.Skip(1))
            {
                string[] normalizedRow;
                if (hasKnownHeaders)
                {
                    string dataName = GetByHeader(row, headerMap, "数据名字", "数据名称");
                    normalizedRow = BuildNormalizedResultRow(
                        dataName,
                        GetByHeader(row, headerMap, "原始标签", "标签", "训练标签"),
                        GetByHeader(row, headerMap, "电机型号"),
                        GetByHeader(row, headerMap, "产线"),
                        GetByHeader(row, headerMap, "电机系列"),
                        GetByHeader(row, headerMap, "规则判定", "突变异音规则结果", "突变规则结果"),
                        GetByHeader(row, headerMap, "综合指标分类判定", "异常指数模型判定", "模型判定", "当前六段模型分段结果", "当前六段模型结果"),
                        GetByHeader(row, headerMap, "综合指标分类分数", "异常指数模型分数", "模型分数", "当前六段模型分数"),
                        GetByHeader(row, headerMap, "总判定"),
                        GetByHeader(row, headerMap, "人工复判"),
                        GetByHeader(row, headerMap, "目标检测判定", "突变异音模型判定"),
                        GetByHeader(row, headerMap, "目标检测正转判定", "突变异音正转判定"),
                        GetByHeader(row, headerMap, "目标检测反转判定", "突变异音反转判定"));
                }
                else if (row.Length >= 13)
                {
                    normalizedRow = BuildNormalizedResultRow(
                        GetCell(row, 0), GetCell(row, 1), GetCell(row, 2), GetCell(row, 3), GetCell(row, 4),
                        GetCell(row, 5), GetCell(row, 7), GetCell(row, 8), string.Empty, GetCell(row, 12));
                }
                else if (row.Length >= 8)
                {
                    normalizedRow = BuildNormalizedResultRow(
                        GetCell(row, 0), string.Empty, string.Empty, string.Empty, string.Empty,
                        "OK", GetCell(row, 3), GetCell(row, 4), string.Empty, GetCell(row, row.Length - 1));
                }
                else if (row.Length >= 5)
                {
                    normalizedRow = BuildNormalizedResultRow(
                        GetCell(row, 0), string.Empty, string.Empty, string.Empty, string.Empty,
                        "OK", GetCell(row, 1), GetCell(row, 2), string.Empty, GetCell(row, row.Length - 1));
                }
                else if (row.Length >= 3)
                {
                    normalizedRow = BuildNormalizedResultRow(
                        GetCell(row, 0), string.Empty, string.Empty, string.Empty, string.Empty,
                        "OK", GetCell(row, 1), GetCell(row, 2), string.Empty, string.Empty);
                }
                else if (row.Length > 0)
                {
                    normalizedRow = BuildNormalizedResultRow(
                        GetCell(row, 0), string.Empty, string.Empty, string.Empty, string.Empty,
                        "未判定", "未执行", string.Empty, string.Empty, string.Empty);
                }
                else
                {
                    normalizedRow = new string[Headers.Length];
                }

                if (normalizedRow.Any(cell => !string.IsNullOrWhiteSpace(cell)))
                    normalized.Add(normalizedRow);
            }

            return normalized;
        }

        private static string[] BuildNormalizedResultRow(
            string dataName,
            string originalLabel,
            string motorModel,
            string productionLine,
            string motorSeries,
            string ruleResult,
            string modelResult,
            string modelScore,
            string overallResult,
            string manualReview,
            string impactResult = "未记录",
            string impactForward = "未记录",
            string impactReverse = "未记录")
        {
            string normalizedRule = NormalizeRuleDecision(ruleResult);
            string normalizedModel = NormalizeModelDecision(modelResult);
            if (string.Equals(normalizedRule, "NG", StringComparison.OrdinalIgnoreCase)
                && (string.IsNullOrWhiteSpace(modelResult)
                    || (modelResult ?? string.Empty).IndexOf("规则拦截", StringComparison.OrdinalIgnoreCase) >= 0))
            {
                normalizedModel = "未执行";
            }

            string normalizedOverall = NormalizeDecision(overallResult);
            if (normalizedOverall != "OK" && normalizedOverall != "NG" && overallResult != "待确认")
                normalizedOverall = BuildOverallDecision(normalizedRule, normalizedModel);
            if (overallResult == "待确认") normalizedOverall = "待确认";

            return new[]
            {
                dataName ?? string.Empty,
                NormalizeLabel(originalLabel, dataName),
                motorModel ?? string.Empty,
                productionLine ?? string.Empty,
                motorSeries ?? string.Empty,
                normalizedModel,
                modelScore ?? string.Empty,
                NormalizeImpactDecision(impactResult),
                NormalizeImpactDecision(impactForward),
                NormalizeImpactDecision(impactReverse),
                normalizedOverall,
                manualReview ?? string.Empty
            };
        }

        private static string NormalizeImpactDecision(string value)
        {
            string text = (value ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(text)) return "未记录";
            if (text == "OK" || text == "NG" || text == "未记录" || text == "未执行"
                || text == "检测失败" || text == "已取消" || text == "采集无效" || text == "已停用") return text;
            return "未完成";
        }

        private static List<string[]> ReadRows(string path)
        {
            var rows = new List<string[]>();
            try
            {
                using (var archive = ZipFile.OpenRead(path))
                {
                    List<string> sharedStrings = ReadSharedStrings(archive);
                    var entry = archive.GetEntry("xl/worksheets/sheet1.xml");
                    if (entry == null)
                        return rows;

                    using (var stream = entry.Open())
                    {
                        XDocument document = XDocument.Load(stream);
                        XNamespace ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
                        foreach (XElement rowElement in document.Descendants(ns + "sheetData").Elements(ns + "row"))
                        {
                            var cellsByIndex = new Dictionary<int, string>();
                            int fallbackIndex = 0;
                            foreach (XElement cellElement in rowElement.Elements(ns + "c"))
                            {
                                int columnIndex = ParseColumnIndex((string)cellElement.Attribute("r"));
                                if (columnIndex < 0)
                                    columnIndex = fallbackIndex;

                                cellsByIndex[columnIndex] = ReadCellValue(cellElement, ns, sharedStrings);
                                fallbackIndex = Math.Max(fallbackIndex + 1, columnIndex + 1);
                            }

                            if (cellsByIndex.Count == 0)
                                continue;

                            int cellCount = cellsByIndex.Keys.Max() + 1;
                            string[] row = new string[cellCount];
                            for (int i = 0; i < cellCount; i++)
                                row[i] = cellsByIndex.ContainsKey(i) ? cellsByIndex[i] : string.Empty;

                            rows.Add(row);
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

        private static List<string> ReadSharedStrings(ZipArchive archive)
        {
            var values = new List<string>();
            var entry = archive.GetEntry("xl/sharedStrings.xml");
            if (entry == null)
                return values;

            try
            {
                using (var stream = entry.Open())
                {
                    XDocument document = XDocument.Load(stream);
                    XNamespace ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
                    foreach (XElement item in document.Descendants(ns + "si"))
                        values.Add(string.Concat(item.Descendants(ns + "t").Select(t => (string)t)));
                }
            }
            catch
            {
                values.Clear();
            }

            return values;
        }

        private static void WriteWorkbook(string path, IReadOnlyList<string[]> rows)
        {
            string directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrWhiteSpace(directory))
                Directory.CreateDirectory(directory);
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
            bool combined = rows.Count > 0 && rows[0].SequenceEqual(Headers);
            if (combined)
            {
                builder.Append("<sheetViews><sheetView workbookViewId=\"0\" showGridLines=\"0\"><pane xSplit=\"1\" ySplit=\"1\" topLeftCell=\"B2\" activePane=\"bottomRight\" state=\"frozen\"/></sheetView></sheetViews>");
                double[] widths = { 46, 12, 18, 10, 12, 20, 20, 20, 18, 18, 12, 16 };
                builder.Append("<cols>");
                for (int c = 0; c < widths.Length; c++)
                    builder.Append("<col min=\"").Append(c + 1).Append("\" max=\"").Append(c + 1).Append("\" width=\"").Append(widths[c]).Append("\" customWidth=\"1\"/>");
                builder.Append("</cols>");
            }
            else builder.Append("<cols><col min=\"1\" max=\"1\" width=\"42\" customWidth=\"1\"/><col min=\"2\" max=\"2\" width=\"14\" customWidth=\"1\"/><col min=\"3\" max=\"7\" width=\"24\" customWidth=\"1\"/></cols>");
            builder.Append("<sheetData>");

            for (int r = 0; r < rows.Count; r++)
            {
                builder.Append("<row r=\"").Append(r + 1).Append("\"");
                if (combined) builder.Append(" ht=\"").Append(r == 0 ? 36 : 32).Append("\" customHeight=\"1\"");
                builder.Append(">");
                for (int c = 0; c < rows[r].Length; c++)
                {
                    int style = combined ? (r == 0 ? 1 : c == Headers.Length - 1 ? 4 : c == 0 ? 2 : 6) : 0;
                    bool numeric = combined && r > 0 && c == 6
                        && double.TryParse(rows[r][c], NumberStyles.Float, CultureInfo.InvariantCulture, out double number)
                        && !double.IsNaN(number) && !double.IsInfinity(number);
                    if (numeric) style = 5;
                    builder.Append("<c r=\"").Append(ColumnName(c + 1)).Append(r + 1).Append("\" s=\"").Append(style);
                    if (numeric)
                    {
                        builder.Append("\"><v>").Append(XmlEncode(rows[r][c])).Append("</v></c>");
                        continue;
                    }
                    builder.Append("\" t=\"inlineStr\"><is><t>");
                    builder.Append(XmlEncode(rows[r][c]));
                    builder.Append("</t></is></c>");
                }
                builder.Append("</row>");
            }

            builder.Append("</sheetData>");
            if (combined) builder.Append("<autoFilter ref=\"A1:").Append(ColumnName(Headers.Length)).Append(rows.Count).Append("\"/>");
            if (combined && rows.Count > 1)
            {
                // Conditional row fills remain aligned when the user sorts records.
                builder.Append("<conditionalFormatting sqref=\"A2:K").Append(rows.Count)
                    .Append("\"><cfRule type=\"expression\" dxfId=\"0\" priority=\"1\"><formula>MOD(ROW(),2)=1</formula></cfRule></conditionalFormatting>");
                builder.Append("<conditionalFormatting sqref=\"L2:L").Append(rows.Count)
                    .Append("\"><cfRule type=\"expression\" dxfId=\"1\" priority=\"2\"><formula>MOD(ROW(),2)=1</formula></cfRule></conditionalFormatting>");
            }
            builder.Append("</worksheet>");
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

        private static Dictionary<string, int> BuildHeaderMap(string[] headerRow)
        {
            var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < headerRow.Length; i++)
            {
                string header = (headerRow[i] ?? string.Empty).Trim();
                if (Headers.Contains(header)
                    || header == "异常指数模型判定"
                    || header == "异常指数模型分数"
                    || header == "突变异音模型判定"
                    || header == "突变异音正转判定"
                    || header == "突变异音反转判定"
                    || header == "数据名称"
                    || header == "标签"
                    || header == "训练标签"
                    || header == "电机型号"
                    || header == "产线"
                    || header == "电机系列"
                    || header == "规则判定"
                    || header == "模型判定"
                    || header == "模型分数"
                    || header == "突变异音规则结果"
                    || header == "突变规则结果"
                    || header == "当前六段模型分段结果"
                    || header == "当前六段模型结果"
                    || header == "当前六段模型分数"
                    || header == "RT-DETR判断结果")
                    map[header] = i;
            }

            return map;
        }

        private static string GetByHeader(string[] row, Dictionary<string, int> headerMap, params string[] names)
        {
            foreach (string name in names)
            {
                int index;
                if (headerMap.TryGetValue(name, out index))
                    return GetCell(row, index);
            }

            return string.Empty;
        }

        private static string GetCell(string[] row, int index)
        {
            return index >= 0 && index < row.Length ? row[index] ?? string.Empty : string.Empty;
        }

        private static string[] EnsureLength(string[] row, int length)
        {
            if (row.Length >= length)
                return row;

            string[] expanded = new string[length];
            Array.Copy(row, expanded, row.Length);
            for (int i = row.Length; i < expanded.Length; i++)
                expanded[i] = string.Empty;
            return expanded;
        }

        private static string NormalizeReviewValue(string value)
        {
            string review = (value ?? string.Empty).Trim();
            Match sixBand = Regex.Match(review, @"^([1-6]_(?:高置信|弱倾向|倾向)(?:OK|NG))$", RegexOptions.IgnoreCase);
            if (sixBand.Success)
                return sixBand.Groups[1].Value;
            if (Regex.IsMatch(review, @"模糊不清|模糊", RegexOptions.IgnoreCase))
                return "模糊不清";
            return string.Equals(review, "NG", StringComparison.OrdinalIgnoreCase) ? "NG" : "OK";
        }

        private static string NormalizeRuleDecision(string value)
        {
            string decision = NormalizeDecision(value);
            if (!string.IsNullOrWhiteSpace(decision))
                return decision;

            string text = (value ?? string.Empty).Trim();
            if (text.IndexOf("通过", StringComparison.OrdinalIgnoreCase) >= 0
                || text.IndexOf("未触发", StringComparison.OrdinalIgnoreCase) >= 0)
                return "OK";

            return "未判定";
        }

        private static string NormalizeModelDecision(string value)
        {
            string text = (value ?? string.Empty).Trim();
            Match band = Regex.Match(text, @"^(?:[1-6]\s*[_\-：:]\s*)?((?:高置信|弱倾向|倾向)(?:OK|NG))$", RegexOptions.IgnoreCase);
            if (band.Success)
                return band.Groups[1].Value.ToUpperInvariant();
            if (text.IndexOf("未执行", StringComparison.OrdinalIgnoreCase) >= 0
                || text.IndexOf("跳过", StringComparison.OrdinalIgnoreCase) >= 0)
                return "未执行";

            string decision = NormalizeDecision(text);
            return string.IsNullOrWhiteSpace(decision) ? "判定失败" : decision;
        }

        private static string NormalizeDecision(string value)
        {
            string text = (value ?? string.Empty).Trim();
            if (text.IndexOf("NG", StringComparison.OrdinalIgnoreCase) >= 0)
                return "NG";
            if (text.IndexOf("OK", StringComparison.OrdinalIgnoreCase) >= 0)
                return "OK";
            return string.Empty;
        }

        private static string BuildOverallDecision(string ruleResult, string modelResult)
        {
            ruleResult = NormalizeDecision(ruleResult);
            modelResult = NormalizeDecision(modelResult);
            if (string.Equals(ruleResult, "NG", StringComparison.OrdinalIgnoreCase)
                || string.Equals(modelResult, "NG", StringComparison.OrdinalIgnoreCase))
                return "NG";

            if (string.Equals(ruleResult, "OK", StringComparison.OrdinalIgnoreCase)
                && string.Equals(modelResult, "OK", StringComparison.OrdinalIgnoreCase))
                return "OK";

            return "待确认";
        }

        private static string NormalizeLabel(string label, string dataName)
        {
            if (Regex.IsMatch(label ?? string.Empty, @"模糊不清|模糊", RegexOptions.IgnoreCase))
                return "模糊不清";
            if (Regex.IsMatch(label ?? string.Empty, @"NG", RegexOptions.IgnoreCase))
                return "NG";
            if (Regex.IsMatch(label ?? string.Empty, @"OK", RegexOptions.IgnoreCase))
                return "OK";

            return InferLabelFromDataName(dataName);
        }

        private static string InferLabelFromDataName(string dataName)
        {
            string value = (dataName ?? string.Empty).Trim();
            if (Regex.IsMatch(value, @"^(模糊不清|模糊)(?:_|-|$)", RegexOptions.IgnoreCase))
                return "模糊不清";

            Match sixBandMatch = Regex.Match(value, @"^(?:[1-6]_)?(?:高置信|弱倾向|倾向)?(OK|NG)(?:_|-|$)", RegexOptions.IgnoreCase);
            if (sixBandMatch.Success)
                return sixBandMatch.Groups[1].Value.ToUpperInvariant();

            if (Regex.IsMatch(value, @"(^|[_\-\s])NG([_\-\s]|$)", RegexOptions.IgnoreCase))
                return "NG";
            if (Regex.IsMatch(value, @"(^|[_\-\s])OK([_\-\s]|$)", RegexOptions.IgnoreCase))
                return "OK";

            return string.Empty;
        }

        private static string ReadCellValue(XElement cellElement, XNamespace ns, List<string> sharedStrings)
        {
            string cellType = (string)cellElement.Attribute("t");
            if (string.Equals(cellType, "inlineStr", StringComparison.OrdinalIgnoreCase))
                return string.Concat(cellElement.Descendants(ns + "t").Select(t => (string)t));

            string rawValue = (string)cellElement.Element(ns + "v") ?? string.Concat(cellElement.Descendants(ns + "t").Select(t => (string)t));
            if (string.Equals(cellType, "s", StringComparison.OrdinalIgnoreCase))
            {
                int sharedStringIndex;
                if (int.TryParse(rawValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out sharedStringIndex)
                    && sharedStringIndex >= 0
                    && sharedStringIndex < sharedStrings.Count)
                    return sharedStrings[sharedStringIndex];
            }

            return rawValue ?? string.Empty;
        }

        private static int ParseColumnIndex(string cellReference)
        {
            Match match = Regex.Match(cellReference ?? string.Empty, @"^([A-Za-z]+)");
            if (!match.Success)
                return -1;

            int column = 0;
            foreach (char c in match.Groups[1].Value.ToUpperInvariant())
                column = column * 26 + (c - 'A' + 1);
            return column - 1;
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
            "<fonts count=\"2\"><font><sz val=\"11\"/><name val=\"Microsoft YaHei\"/></font><font><b/><sz val=\"11\"/><color rgb=\"FFFFFFFF\"/><name val=\"Microsoft YaHei\"/></font></fonts>" +
            "<fills count=\"4\"><fill><patternFill patternType=\"none\"/></fill><fill><patternFill patternType=\"gray125\"/></fill><fill><patternFill patternType=\"solid\"><fgColor rgb=\"FF24476A\"/><bgColor indexed=\"64\"/></patternFill></fill><fill><patternFill patternType=\"solid\"><fgColor rgb=\"FFFFF2CC\"/><bgColor indexed=\"64\"/></patternFill></fill></fills>" +
            "<borders count=\"1\"><border/></borders>" +
            "<cellStyleXfs count=\"1\"><xf numFmtId=\"0\" fontId=\"0\" fillId=\"0\" borderId=\"0\"/></cellStyleXfs>" +
            "<cellXfs count=\"7\">" +
            "<xf numFmtId=\"0\" fontId=\"0\" fillId=\"0\" borderId=\"0\" xfId=\"0\"/>" +
            "<xf numFmtId=\"0\" fontId=\"1\" fillId=\"2\" borderId=\"0\" xfId=\"0\" applyAlignment=\"1\"><alignment horizontal=\"center\" vertical=\"center\" wrapText=\"1\"/></xf>" +
            "<xf numFmtId=\"49\" fontId=\"0\" fillId=\"0\" borderId=\"0\" xfId=\"0\" applyNumberFormat=\"1\" applyAlignment=\"1\"><alignment horizontal=\"left\" vertical=\"center\" wrapText=\"1\"/></xf>" +
            "<xf numFmtId=\"10\" fontId=\"0\" fillId=\"0\" borderId=\"0\" xfId=\"0\" applyNumberFormat=\"1\" applyAlignment=\"1\"><alignment vertical=\"center\"/></xf>" +
            "<xf numFmtId=\"0\" fontId=\"0\" fillId=\"3\" borderId=\"0\" xfId=\"0\" applyAlignment=\"1\"><alignment vertical=\"center\"/></xf>" +
            "<xf numFmtId=\"2\" fontId=\"0\" fillId=\"0\" borderId=\"0\" xfId=\"0\" applyNumberFormat=\"1\" applyAlignment=\"1\"><alignment vertical=\"center\"/></xf>" +
            "<xf numFmtId=\"49\" fontId=\"0\" fillId=\"0\" borderId=\"0\" xfId=\"0\" applyNumberFormat=\"1\" applyAlignment=\"1\"><alignment horizontal=\"center\" vertical=\"center\" wrapText=\"1\"/></xf></cellXfs>" +
            "<dxfs count=\"2\">" +
            "<dxf><fill><patternFill patternType=\"solid\"><fgColor rgb=\"FFF0F4F8\"/><bgColor indexed=\"64\"/></patternFill></fill></dxf>" +
            "<dxf><fill><patternFill patternType=\"solid\"><fgColor rgb=\"FFFFF8E5\"/><bgColor indexed=\"64\"/></patternFill></fill></dxf>" +
            "</dxfs></styleSheet>";
    }
}
