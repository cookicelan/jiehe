using System.Globalization;
using System.Reflection;
using System.IO.Compression;
using System.Xml.Linq;
using System.Text.Json;
using BRCDAQdemo.Core;
using BRCDAQdemo.Core.ViewModels;

void Check(bool ok, string message) { if (!ok) throw new Exception(message); Console.WriteLine("PASS: " + message); }
if (args.Length == 1 && args[0] == "--normal-policy-only")
{
    Check(ImpactDetectionPolicy.Enabled, "normal build keeps DETR enabled");
    return;
}
Check(!ImpactDetectionPolicy.Enabled, "comparison assembly has DETR disabled at build time");
Check(!Directory.Exists(Path.Combine(AppContext.BaseDirectory, "ImpactModel")), "no DETR runtime or weights in test package");
string anomaly = Path.Combine(AppContext.BaseDirectory, "AnomalyModel");
foreach (string file in Directory.GetFiles(args[0], "*", SearchOption.AllDirectories))
{
    string dest = Path.Combine(anomaly, Path.GetRelativePath(args[0], file));
    Directory.CreateDirectory(Path.GetDirectoryName(dest)!); File.Copy(file, dest, true);
}
using var golden = JsonDocument.Parse(File.ReadAllText(args[1]));
var sample = golden.RootElement[0];
string input = Path.Combine(AppContext.BaseDirectory, "sample-data");
Directory.CreateDirectory(input);
string CopyInput(string key) { string source = sample.GetProperty(key).GetString()!; string dest = Path.Combine(input, Path.GetFileName(source)); File.Copy(source, dest, true); return dest; }
string forward = CopyInput("forward"), reverse = CopyInput("reverse");
using var vm = new ScopeWindowViewModel();
const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
var type = vm.GetType();
await vm.PreloadInferenceServiceAsync();
Check(type.GetField("_detrClient", flags)!.GetValue(vm) == null && vm.DetrResultText.Contains("已停用"), "startup does not construct or warm DETR client");
Check(vm.Title.Contains("对照版"), "comparison state is visible in window title");
await (Task)type.GetMethod("RunDetrPairAsync", flags)!.Invoke(vm, new object[] { forward, reverse, CancellationToken.None })!;
Check(type.GetField("_detrClient", flags)!.GetValue(vm) == null && !Directory.Exists(Path.Combine(input, "突变异音检测")), "inference entry skips DETR and creates no images/folders");
using (var guarded = new DetrInferenceClient(_ => { }))
{
    try { await guarded.WarmupAsync(CancellationToken.None); throw new Exception("Guard did not reject direct access"); }
    catch (InvalidOperationException ex) { Check(ex.Message.Contains("已停用"), "client guard blocks direct model startup"); }
}
object Capture(string path, bool valid)
{
    var qualityType = type.GetNestedType("CaptureQualityResult", BindingFlags.NonPublic)!;
    var captureType = type.GetNestedType("CaptureDirectionResult", BindingFlags.NonPublic)!;
    var quality = Activator.CreateInstance(qualityType)!;
    qualityType.GetProperty("Passed")!.SetValue(quality, valid);
    qualityType.GetProperty("Message")!.SetValue(quality, valid ? "" : "无有效采集数据");
    var capture = Activator.CreateInstance(captureType)!;
    captureType.GetProperty("FilePath")!.SetValue(capture, path);
    captureType.GetProperty("Quality")!.SetValue(capture, quality);
    captureType.GetProperty("SampleRate")!.SetValue(capture, 51200d);
    return capture;
}
async Task Analyze(bool valid) => await (Task)type.GetMethod("AnalyzeCapturedPairAsync", flags)!.Invoke(vm, new[] { Capture(forward, valid), Capture(reverse, valid), (object)CancellationToken.None })!;
await Analyze(true);
Check(Math.Abs(double.Parse(vm.NgZeroMissInferenceScoreText, CultureInfo.InvariantCulture) + 1.7381984625143145) < 1e-10, "anomaly index retains actual TDMS reference score");
Check(vm.DetrResultText.Contains("已停用") && vm.DetrForwardImagePath == "" && vm.DetrReverseImagePath == "", "completed analysis remains visibly disabled without stale images");
await Analyze(true);
await Analyze(false);
Check(type.GetField("_detrClient", flags)!.GetValue(vm) == null, "repeated valid/invalid runs never create DETR client");
string book = (string)type.GetField("_lastInferenceWorkbookPath", flags)!.GetValue(vm)!;
using var zip = ZipFile.OpenRead(book);
using var stream = zip.GetEntry("xl/worksheets/sheet1.xml")!.Open();
XNamespace ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
var rows = XDocument.Load(stream).Descendants(ns + "row").Select(row => row.Elements(ns + "c").Select(c => (string?)c.Element(ns + "v") ?? string.Concat(c.Descendants(ns + "t").Select(t => t.Value))).ToArray()).ToArray();
Check(rows.Length == 4 && rows[1].Length == 12 && rows.Skip(1).All(r => r[7] == "已停用"), "one row per run; workbook explicitly marks disabled model");
Check(rows[1][10] == "待确认" && rows[2][10] == "待确认" && rows[3][10] == "NG", "disabled model never becomes a false OK; invalid capture retains NG");
Check(rows[1][5].Contains("OK") && rows[1][5] != "OK", "six-band classification retained");
Check(!Directory.Exists(Path.Combine(input, "突变异音检测")), "no DETR files generated after complete analysis");
Console.WriteLine("ALL DISABLED-DETR CHECKS PASSED");
