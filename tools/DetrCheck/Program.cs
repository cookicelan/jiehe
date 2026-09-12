using System.Globalization;
using System.Reflection;
using System.Text.Json;
using BRCDAQdemo.Core;
using BRCDAQdemo.Core.ViewModels;

static void Check(bool passed, string message)
{
    if (!passed) throw new Exception(message);
    Console.WriteLine("PASS: " + message);
}
static void CopyTree(string source, string destination)
{
    foreach (var file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
    {
        var target = Path.Combine(destination, Path.GetRelativePath(source, file));
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.Copy(file, target, true);
    }
}
string package = Path.Combine(AppContext.BaseDirectory, DetrInferenceClient.PackageName);
CopyTree(args[0], package);
using var golden = JsonDocument.Parse(File.ReadAllText(args[1]));
var item = golden.RootElement[0];
string input = Path.Combine(AppContext.BaseDirectory, "sample-data");
Directory.CreateDirectory(input);
string forward = Path.Combine(input, Path.GetFileName(item.GetProperty("forward").GetString()!));
string reverse = Path.Combine(input, Path.GetFileName(item.GetProperty("reverse").GetString()!));
File.Copy(item.GetProperty("forward").GetString()!, forward, true);
File.Copy(item.GetProperty("reverse").GetString()!, reverse, true);
using var client = new DetrInferenceClient(Console.WriteLine);
var ready = await client.WarmupAsync(CancellationToken.None);
Check(ready.Ready && ready.Sha256 == DetrInferenceClient.ModelSha256, "C# service handshake verifies supplied R101");
var result = await client.InferPairAsync(forward, reverse, Path.Combine(input, "DETR_R101"), CancellationToken.None);
Check(result.ForwardResult == item.GetProperty("labels")[0].GetString() && result.ReverseResult == item.GetProperty("labels")[1].GetString(), "C# DETR results match reference");
Check(Math.Abs(result.ForwardConfidence - item.GetProperty("confidence")[0].GetDouble()) < 1e-4, "C# DETR confidence matches reference");
Check(File.Exists(result.ForwardImage) && File.Exists(result.ReverseImage), "C# decoded Unicode image paths exist");
Check(Path.GetDirectoryName(result.ForwardImage) == Path.GetDirectoryName(result.ReverseImage)
    && Path.GetFileName(result.ForwardImage) == "正转_检测结果.png" && Path.GetFileName(result.ReverseImage) == "反转_检测结果.png",
    "both direction images share one output directory and distinct filenames");
string pairOutput = Path.GetDirectoryName(result.ForwardImage)!;
Check(Directory.GetDirectories(pairOutput).Length == 0 && Directory.GetFiles(pairOutput).Length == 6,
    "one sample contains four PNG images and two JSON results without direction subdirectories");
foreach (string direction in new[] { "正转", "反转" })
{
    using var saved = JsonDocument.Parse(File.ReadAllText(Path.Combine(pairOutput, direction + "_结果.json")));
    Check(File.Exists(saved.RootElement.GetProperty("image_png").GetString()) && File.Exists(saved.RootElement.GetProperty("spectrogram_png").GetString()), "saved JSON points to valid direction images");
}
Check(!Directory.GetFiles(input, "*.xlsx", SearchOption.AllDirectories).Any(), "native detector emits no separate workbook");
foreach (var ng in golden.RootElement.EnumerateArray().Skip(1))
{
    var ngResult = await client.InferPairAsync(ng.GetProperty("forward").GetString()!, ng.GetProperty("reverse").GetString()!, Path.Combine(input, "ng-detection"), CancellationToken.None);
    Check(ngResult.ForwardResult == ng.GetProperty("labels")[0].GetString() && ngResult.ReverseResult == ng.GetProperty("labels")[1].GetString()
        && Math.Abs(ngResult.ForwardConfidence - ng.GetProperty("confidence")[0].GetDouble()) < 1e-4
        && Math.Abs(ngResult.ReverseConfidence - ng.GetProperty("confidence")[1].GetDouble()) < 1e-4, "NG pair model predictions remain equal to reference");
}
client.Dispose();

using var vm = new ScopeWindowViewModel();
const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
var vmType = typeof(ScopeWindowViewModel);
async Task RunDetr() => await (Task)vmType.GetMethod("RunDetrPairAsync", flags)!.Invoke(vm, new object[] { forward, reverse, CancellationToken.None })!;
vm.NgZeroMissInferenceScoreText = "SVM-unchanged";
await RunDetr();
Check(vm.DetrResultText == result.Result && !vm.DetrBusy, "acquisition DETR viewmodel publishes result and images");
string motorFolder = Path.GetDirectoryName(vm.DetrForwardImagePath)!;
Check(motorFolder == Path.GetDirectoryName(vm.DetrReverseImagePath)
    && Path.GetFileName(Path.GetDirectoryName(motorFolder)) == "突变异音检测"
    && Directory.GetDirectories(Path.GetDirectoryName(motorFolder)!).Length == 1,
    "host creates exactly one motor folder under impact detection for the pair");
Check(vm.NgZeroMissInferenceScoreText == "SVM-unchanged", "DETR success leaves SVM score untouched");
string weights = Path.Combine(package, "models", "model.pth");
try
{
    File.WriteAllText(weights, "wrong model");
    await RunDetr();
    Check(vm.DetrResultText == "等待生成" && vm.DetrForwardText == "检测失败" && vm.NgZeroMissInferenceScoreText == "SVM-unchanged", "DETR model replacement rejected without corrupting SVM result");
}
finally { File.Copy(Path.Combine(args[0], "models", "model.pth"), weights, true); }

string svmSource = args[2];
string svmPackage = Path.Combine(AppContext.BaseDirectory, ScopeWindowViewModel.SixBandTimeDomainPackageDirectoryName);
CopyTree(svmSource, svmPackage);
var task = (Task)vmType.GetMethod("RunSixBandInferenceAsync", flags)!.Invoke(vm, new object?[] { svmPackage, ScopeWindowViewModel.SixBandDefaultModelKey, "SVM regression", forward, reverse, CancellationToken.None, null })!;
await task;
var svm = task.GetType().GetProperty("Result")!.GetValue(task)!;
Check((bool)svm.GetType().GetProperty("Success")!.GetValue(svm)!, "original SVM inference still succeeds");
double score = double.Parse((string)svm.GetType().GetProperty("ScoreText")!.GetValue(svm)!, CultureInfo.InvariantCulture);
Check(Math.Abs(score + 1.7381984625143145) < 1e-10, "SVM score remains equal to pre-V52 result");
object Capture(string path, bool valid)
{
    var qualityType = vmType.GetNestedType("CaptureQualityResult", BindingFlags.NonPublic)!;
    var captureType = vmType.GetNestedType("CaptureDirectionResult", BindingFlags.NonPublic)!;
    var quality = Activator.CreateInstance(qualityType)!;
    qualityType.GetProperty("Passed")!.SetValue(quality, valid);
    qualityType.GetProperty("Message")!.SetValue(quality, valid ? "" : "无有效采集数据");
    var capture = Activator.CreateInstance(captureType)!;
    captureType.GetProperty("FilePath")!.SetValue(capture, path);
    captureType.GetProperty("Quality")!.SetValue(capture, quality);
    captureType.GetProperty("SampleRate")!.SetValue(capture, 51200d);
    return capture;
}
async Task Analyze(bool valid) => await (Task)vmType.GetMethod("AnalyzeCapturedPairAsync", flags)!
    .Invoke(vm, new[] { Capture(forward, valid), Capture(reverse, valid), (object)CancellationToken.None })!;
await Analyze(true);
List<string[]> WorkbookRows()
{
    string path = (string)vmType.GetField("_lastInferenceWorkbookPath", flags)!.GetValue(vm)!;
    using var zip = System.IO.Compression.ZipFile.OpenRead(path);
    using var stream = zip.GetEntry("xl/worksheets/sheet1.xml")!.Open();
    System.Xml.Linq.XNamespace ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    return System.Xml.Linq.XDocument.Load(stream).Descendants(ns + "row").Select(row => row.Elements(ns + "c")
        .Select(c => (string?)c.Element(ns + "v") ?? string.Concat(c.Descendants(ns + "t").Select(t => t.Value))).ToArray()).ToList();
}
var merged = WorkbookRows();
string expectedBand = System.Text.RegularExpressions.Regex.Replace(vm.NgZeroMissInferenceThresholdText, @"^\d+\s*[_\-：:]\s*", "");
Check(merged.Count == 2 && merged[1][5] == expectedBand && expectedBand != "OK" && merged[1][7] == result.Result && merged[1][8] == result.ForwardResult
    && merged[1][9] == result.ReverseResult && merged[1].Length == 12,
    "full pipeline saves exactly one row after both model results are available without confidence columns");
Check(vm.DetrResultText == result.Result, "full acquisition analysis runs detection without old rules or fixed matrix service");
Check(Math.Abs(double.Parse(vm.NgZeroMissInferenceScoreText, CultureInfo.InvariantCulture) - score) < 1e-10,
    "full acquisition analysis preserves anomaly index");
Check(vmType.GetField("_normalizedSpectrogramProcess", flags)!.GetValue(vm) == null, "obsolete image process is never started");
Check(!vm.Logs.Any(line => System.Text.RegularExpressions.Regex.IsMatch(line, "SVM|DETR|ResNet|cuda|six_band", System.Text.RegularExpressions.RegexOptions.IgnoreCase)),
    "operator logs contain no algorithm names");
await Analyze(false);
merged = WorkbookRows();
Check(merged.Count == 3 && merged[2][5] == "未执行" && merged[2][7] == "未执行" && merged[2][10] == "NG", "invalid next capture appends once and does not reuse the preceding detector result");
Check(Directory.GetFiles(input, "*.xlsx", SearchOption.AllDirectories).All(p => Path.GetFileName(p) == "推理结果.xlsx"), "only combined inference workbook exists");
Check(vm.NgZeroMissInferenceScoreText == "规则拦截" && vm.DetrResultText == "等待生成",
    "invalid acquisition still skips both models");
Check(BusinessLogFormatter.Format("六段时域增强模型服务：INFO sklearn initialized") == null, "dependency diagnostics suppressed");
Check(BusinessLogFormatter.Format("DETR R101已载入") == "突变异音检测模型已载入", "algorithm label translated");
Check(BusinessLogFormatter.Format("训练程序：ModuleNotFoundError: No module named 'ultralytics'")!.Contains("运行组件缺失"), "missing dependency explained in business terms");
Console.WriteLine("ALL CHECKS PASSED");
