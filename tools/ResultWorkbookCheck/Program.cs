using System.IO.Compression;
using System.Xml.Linq;
using BRCDAQdemo.Core;

string output = Path.GetFullPath(args[0]);
Directory.CreateDirectory(output);
if (BusinessLogFormatter.Format("SVM分数 0.12") != "综合指标分类分数 0.12"
    || BusinessLogFormatter.Format("DETR R101已载入") != "目标检测已载入")
    throw new Exception("模型显示名称未按业务名称转换。");
XNamespace ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
string[] headers = { "数据名字", "原始标签", "电机型号", "产线", "电机系列", "综合指标分类判定", "综合指标分类分数", "目标检测判定", "目标检测正转判定", "目标检测反转判定", "总判定", "人工复判" };
void Check(bool ok, string message)
{
    if (!ok) throw new Exception(message);
    Console.WriteLine("PASS: " + message);
}
List<string[]> Read(string path)
{
    using var archive = ZipFile.OpenRead(path);
    using var stream = archive.GetEntry("xl/worksheets/sheet1.xml")!.Open();
    return XDocument.Load(stream).Descendants(ns + "row").Select(row =>
        row.Elements(ns + "c").Select(cell => (string?)cell.Element(ns + "v") ?? string.Concat(cell.Descendants(ns + "t").Select(t => t.Value))).ToArray()).ToList();
}
void Append(string path, string name, string rule, string model, string score) =>
    XlsxResultWriter.AppendResult(path, name, "OK", "01060732001", "A75", "600", rule, model, score, "OK", "OK", "OK");
void Fixture(string path, string[] oldHeaders, params string[][] rows)
{
    Append(path, "placeholder", "OK", "OK", "0");
    using var archive = ZipFile.Open(path, ZipArchiveMode.Update);
    archive.GetEntry("xl/worksheets/sheet1.xml")!.Delete();
    var all = new[] { oldHeaders }.Concat(rows).ToArray();
    var doc = new XDocument(new XElement(ns + "worksheet", new XElement(ns + "sheetData",
        all.Select((row, r) => new XElement(ns + "row", new XAttribute("r", r + 1),
            row.Select((text, c) => new XElement(ns + "c", new XAttribute("r", ((char)('A' + c)).ToString() + (r + 1)),
                new XAttribute("t", "inlineStr"), new XElement(ns + "is", new XElement(ns + "t", text)))))))));
    using var stream = archive.CreateEntry("xl/worksheets/sheet1.xml").Open();
    doc.Save(stream);
}

string fresh = Path.Combine(output, "推理结果_新版验证.xlsx");
Append(fresh, "OK_正反转样本", "OK", "OK", "-0.8800");
Append(fresh, "NG_正反转样本", "OK", "NG", "1.2300");
XlsxResultWriter.SetManualReview(fresh, "OK_正反转样本", "模糊不清");
var actual = Read(fresh);
Check(actual[0].SequenceEqual(headers) && actual.All(row => row.Length == 12), "12 explicit columns in one sheet; no rule column");
Check(actual[1][5] == "OK" && actual[1][6] == "-0.8800" && actual[1][10] == "OK" && actual[1][11] == "模糊不清",
    "repeat append and manual review preserve model, score and overall decision");
Check(actual[2][5] == "NG" && actual[2][6] == "1.2300" && actual[2][10] == "NG", "NG record retains correct values");

string migrated = Path.Combine(output, "推理结果_V55旧表迁移.xlsx");
Fixture(migrated,
    new[] { "数据名字", "原始标签", "电机型号", "产线", "电机系列", "规则判定", "模型判定", "模型分数", "总判定", "人工复判" },
    new[] { "OK_旧样本", "OK", "01060732001", "A75", "600", "OK", "OK", "-2.34", "OK", "1_高置信OK" },
    new[] { "NG_历史规则样本", "NG", "01060732002", "A68", "600", "NG", "OK", "-0.42", "NG", "NG" });
Append(migrated, "OK_新样本", "OK", "OK", "-1.23");
actual = Read(migrated);
Check(actual.Count == 4 && actual[0].SequenceEqual(headers), "legacy ten-column workbook migrates without losing rows");
Check(actual[1].SequenceEqual(new[] { "OK_旧样本", "OK", "01060732001", "A75", "600", "OK", "-2.34", "未记录", "未记录", "未记录", "OK", "1_高置信OK" }),
    "legacy metadata, score and review retain correct columns");
Check(actual[2][5] == "OK" && actual[2][6] == "-0.42" && actual[2][10] == "NG" && actual[2][11] == "NG",
    "historical overall decision is preserved rather than recomputed as a different result");
XlsxResultWriter.SetManualReview(migrated, "OK_新样本", "NG");
Append(migrated, "OK_再次追加", "OK", "OK", "-1.5");
Check(Read(migrated)[3][11] == "NG", "subsequent writes to migrated workbook retain manual review");

string reordered = Path.Combine(output, "推理结果_旧列别名与重排.xlsx");
Fixture(reordered, new[] { "人工复判", "当前六段模型分数", "数据名称", "当前六段模型分段结果", "突变异音规则结果" },
    new[] { "NG", "2.71", "NG_更早旧样本", "6_高置信NG", "通过" });
Append(reordered, "OK_追加样本", "OK", "OK", "-1");
actual = Read(reordered);
Check(actual[1][0] == "NG_更早旧样本" && actual[1][5] == "高置信NG" && actual[1][6] == "2.71" && actual[1][11] == "NG",
    "older header aliases and reordered columns are mapped by name");
string sample = Path.Combine(output, "merged-sample.xlsx");
void Sample(string name, string model, string score, string impact, string f, string r, string quality = "OK") =>
    XlsxResultWriter.AppendResult(sample, name, "OK", "01060732001", "A75", "600", quality, model, score, impact, f, r);
Sample("示例01_两个模型均OK", "1_高置信OK", "-1.74", "OK", "OK", "OK");
Sample("示例02_仅异常指数NG", "4_弱倾向NG", "0.05", "OK", "OK", "OK");
Sample("示例03_突变异音反转NG", "2_倾向OK", "-0.85", "NG", "OK", "NG");
Sample("示例04_两个模型均NG", "6_高置信NG", "2.15", "NG", "NG", "NG");
Sample("示例05_突变异音检测失败", "3_弱倾向OK", "-0.10", "检测失败", "检测失败", "检测失败");
Sample("示例06_采集无效跳过模型", "未执行", "", "未执行", "未执行", "未执行", "NG");
Sample("示例07_异常指数失败", "判定失败", "", "OK", "OK", "OK");
Sample("示例08_倾向NG且检测取消", "5_倾向NG", "0.8", "已取消", "已取消", "已取消");
XlsxResultWriter.SetManualReview(sample, "示例03_突变异音反转NG", "NG");
actual = Read(sample);
Check(actual.Skip(1).Select(row => row[10]).SequenceEqual(new[] { "OK", "NG", "NG", "NG", "待确认", "NG", "待确认", "NG" }), "combined decisions cover all bands, either NG, both OK, failed, invalid and canceled; pending survives rewrite");
Check(actual.Skip(1).Select(row => row[5]).SequenceEqual(new[] { "高置信OK", "弱倾向NG", "倾向OK", "高置信NG", "弱倾向OK", "未执行", "判定失败", "倾向NG" }), "all six threshold bands survive repeated append and manual review without collapsing to OK/NG");
Check(actual[3][11] == "NG" && actual[3][9] == "NG", "manual review preserves direction-specific result");
File.WriteAllText(Path.Combine(output, "sample-rows.json"), System.Text.Json.JsonSerializer.Serialize(actual));
using (var archive = ZipFile.OpenRead(sample))
{
    Check(archive.Entries.Count(e => e.FullName.StartsWith("xl/worksheets/") && e.FullName.EndsWith(".xml")) == 1, "single worksheet");
    using var stream = archive.GetEntry("xl/worksheets/sheet1.xml")!.Open();
    var sheet = XDocument.Load(stream);
    Check(sheet.Descendants(ns + "pane").Any() && sheet.Descendants(ns + "autoFilter").Any(), "header and identifier frozen; filter available");
    Check(sheet.Descendants(ns + "conditionalFormatting").Select(x => (string?)x.Attribute("sqref")).SequenceEqual(new[] { "A2:K9", "L2:L9" })
        && sheet.Descendants(ns + "formula").All(f => f.Value == "MOD(ROW(),2)=1"), "alternating fills cover all data rows and manual review after rewrites");
}
string v57 = Path.Combine(output, "v57-migration.xlsx");
Fixture(v57, new[] { "数据名字", "原始标签", "电机型号", "产线", "电机系列", "异常指数模型判定", "异常指数模型分数", "总判定", "人工复判" },
    new[] { "旧版样本", "OK", "01060732001", "A75", "600", "OK", "-1", "OK", "NG" });
Append(v57, "新版样本", "OK", "OK", "-1");
Check(Read(v57)[1][7] == "未记录" && Read(v57)[1][11] == "NG", "V57 migration preserves manual review and labels missing detector history");
string v58 = Path.Combine(output, "v58-migration.xlsx");
Fixture(v58, new[] { "数据名字", "原始标签", "电机型号", "产线", "电机系列", "异常指数模型判定", "异常指数模型分数", "突变异音模型判定", "突变异音正转判定", "突变异音反转判定", "突变异音正转NG置信度", "突变异音反转NG置信度", "总判定", "人工复判" },
    new[] { "V58样本", "OK", "01060732001", "A75", "600", "OK", "-1", "NG", "OK", "NG", "0.01", "0.91", "NG", "模糊不清" });
Append(v58, "新版样本", "OK", "OK", "-1");
var v58Rows = Read(v58);
Check(v58Rows.Count == 3 && v58Rows.All(row => row.Length == 12) && !v58Rows[0].Any(h => h.Contains("置信度")), "V58 confidence columns removed during append");
Check(v58Rows[1][7] == "NG" && v58Rows[1][8] == "OK" && v58Rows[1][9] == "NG" && v58Rows[1][10] == "NG" && v58Rows[1][11] == "模糊不清", "V58 migration preserves both model decisions, directions, overall and manual review");
XlsxResultWriter.SetManualReview(v58, "V58样本", "NG");
Check(Read(v58)[1][11] == "NG" && Read(v58)[1][10] == "NG", "manual review targets new last column");
Console.WriteLine("ALL WORKBOOK CHECKS PASSED");
