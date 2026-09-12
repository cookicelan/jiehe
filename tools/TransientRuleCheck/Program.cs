using System.Globalization;
using System.IO.Compression;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using BRCDAQdemo.Avalonia;
using BRCDAQdemo.Core;
using SkiaSharp;

const string DefaultTrainingRoot = @"E:\李\公司安排\捷和电机\train\训练集截止到0824";
const string DefaultExpectedJson = @"E:\李\BRC公司记录\公司安排\捷和电机\build\customer_rule_intro_20260827_v4\signal-data\rms_numeric_qa.json";
const string DefaultDataRoot = @"E:\李\公司安排\捷和电机\data";

static void Require(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException(message);
}

static string TimestampKey(string path)
{
    Match match = Regex.Match(Path.GetFileName(path), @"20\d{6}_\d{6}");
    return match.Success ? match.Value : string.Empty;
}

static (string Forward, string Reverse) ResolvePair(IEnumerable<string> files, string key)
{
    string[] pair = files.Where(path => TimestampKey(path) == key).ToArray();
    Require(pair.Length == 2, key + " 应有正反转两个文件，实际为 " + pair.Length + "。 ");
    string? forward = pair.FirstOrDefault(path => Path.GetFileName(path).Contains("正转", StringComparison.Ordinal));
    string? reverse = pair.FirstOrDefault(path => Path.GetFileName(path).Contains("反转", StringComparison.Ordinal));
    Require(forward != null && reverse != null, key + " 无法识别正反转文件。 ");
    return (forward!, reverse!);
}

static TransientRuleEvaluation Evaluate(string forwardPath, string reversePath)
{
    TdmsAudioPlaybackService.TdmsChannelData forward = TdmsAudioPlaybackService.ReadChannelOne(forwardPath);
    TdmsAudioPlaybackService.TdmsChannelData reverse = TdmsAudioPlaybackService.ReadChannelOne(reversePath);
    Require(Math.Abs(forward.SampleRate - reverse.SampleRate) <= 0.5, "正反转采样率不一致。 ");
    return TransientRuleEvaluator.EvaluatePair(forward.Samples, reverse.Samples, forward.SampleRate, CancellationToken.None);
}

static List<string[]> ReadWorkbookRows(string path)
{
    using ZipArchive archive = ZipFile.OpenRead(path);
    var sharedStrings = new List<string>();
    ZipArchiveEntry? sharedEntry = archive.GetEntry("xl/sharedStrings.xml");
    if (sharedEntry != null)
    {
        using Stream sharedStream = sharedEntry.Open();
        XDocument sharedDocument = XDocument.Load(sharedStream);
        XNamespace sharedNs = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        sharedStrings.AddRange(sharedDocument.Descendants(sharedNs + "si")
            .Select(item => string.Concat(item.Descendants(sharedNs + "t").Select(value => value.Value))));
    }

    ZipArchiveEntry? entry = archive.GetEntry("xl/worksheets/sheet1.xml");
    Require(entry != null, "测试工作簿缺少 sheet1.xml。 ");
    using Stream stream = entry!.Open();
    XDocument document = XDocument.Load(stream);
    XNamespace ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    return document.Descendants(ns + "sheetData")
        .Elements(ns + "row")
        .Select(row =>
        {
            var cells = new Dictionary<int, string>();
            int fallbackColumn = 0;
            foreach (XElement cell in row.Elements(ns + "c"))
            {
                string reference = cell.Attribute("r")?.Value ?? string.Empty;
                Match referenceMatch = Regex.Match(reference, @"^([A-Za-z]+)");
                int column = 0;
                if (referenceMatch.Success)
                {
                    foreach (char character in referenceMatch.Groups[1].Value.ToUpperInvariant())
                        column = column * 26 + character - 'A' + 1;
                    column--;
                }
                else
                {
                    column = fallbackColumn;
                }

                string value;
                if (string.Equals(cell.Attribute("t")?.Value, "s", StringComparison.OrdinalIgnoreCase)
                    && int.TryParse(cell.Element(ns + "v")?.Value, out int sharedIndex)
                    && sharedIndex >= 0
                    && sharedIndex < sharedStrings.Count)
                {
                    value = sharedStrings[sharedIndex];
                }
                else
                {
                    value = string.Concat(cell.Descendants(ns + "t").Select(item => item.Value));
                    if (string.IsNullOrEmpty(value))
                        value = cell.Element(ns + "v")?.Value ?? string.Empty;
                }

                cells[column] = value;
                fallbackColumn = Math.Max(fallbackColumn + 1, column + 1);
            }

            if (cells.Count == 0)
                return Array.Empty<string>();
            string[] values = new string[cells.Keys.Max() + 1];
            foreach ((int column, string value) in cells)
                values[column] = value;
            return values;
        })
        .Where(row => row.Length > 0)
        .ToList();
}

static void RequireRuleImage(string path, string label)
{
    Require(File.Exists(path) && new FileInfo(path).Length > 15_000, label + "未正确生成。 ");
    using SKBitmap bitmap = SKBitmap.Decode(path);
    Require(bitmap != null && bitmap.Width == 1800 && bitmap.Height == 660,
        label + "尺寸异常，应为仅保留规则曲线的1800×660。 ");
}

string[] positionalArguments = args.Where(value => !value.StartsWith("--", StringComparison.Ordinal)).ToArray();
string trainingRoot = positionalArguments.Length > 0 ? positionalArguments[0] : DefaultTrainingRoot;
string expectedJsonPath = positionalArguments.Length > 1 ? positionalArguments[1] : DefaultExpectedJson;
string dataRoot = positionalArguments.Length > 2 ? positionalArguments[2] : DefaultDataRoot;
bool fullOkScan = args.Any(value => string.Equals(value, "--full", StringComparison.OrdinalIgnoreCase));
bool captureUi = args.Any(value => string.Equals(value, "--capture-ui", StringComparison.OrdinalIgnoreCase));
string? capturePidArgument = args.FirstOrDefault(value => value.StartsWith("--capture-pid=", StringComparison.OrdinalIgnoreCase));
int capturePid = 0;
if (capturePidArgument != null)
    int.TryParse(capturePidArgument.Substring("--capture-pid=".Length), out capturePid);
Require(Directory.Exists(trainingRoot), "未找到训练集：" + trainingRoot);
Require(File.Exists(expectedJsonPath), "未找到Python基准结果：" + expectedJsonPath);
Require(Directory.Exists(dataRoot), "未找到采集数据目录：" + dataRoot);

string[] allFiles = Directory.GetFiles(trainingRoot, "*.tdms", SearchOption.AllDirectories);
string[] capturedFiles = Directory.GetFiles(dataRoot, "*.tdms", SearchOption.AllDirectories);
using JsonDocument expectedDocument = JsonDocument.Parse(File.ReadAllText(expectedJsonPath));
JsonElement records = expectedDocument.RootElement.GetProperty("peak_records");
double maximumScoreError = 0;
double maximumTimeError = 0;
int detectedTargets = 0;
TransientRuleEvaluation? imageEvaluation = null;
string imageForward = string.Empty;
string imageReverse = string.Empty;

foreach (JsonElement record in records.EnumerateArray())
{
    string key = record.GetProperty("key").GetString()!;
    int branchNumber = record.GetProperty("term").GetInt32();
    (string forwardPath, string reversePath) = ResolvePair(allFiles, key);
    TransientRuleEvaluation evaluation = Evaluate(forwardPath, reversePath);
    TransientRuleBranchResult branch = evaluation.Branches.Single(value => value.Branch == branchNumber);
    JsonElement[] expectedPeaks = record.GetProperty("peaks").EnumerateArray().ToArray();
    double expectedForwardScore = expectedPeaks.Single(value => value.GetProperty("direction").GetString() == "正转").GetProperty("score_db").GetDouble();
    double expectedReverseScore = expectedPeaks.Single(value => value.GetProperty("direction").GetString() == "反转").GetProperty("score_db").GetDouble();
    double expectedForwardTime = expectedPeaks.Single(value => value.GetProperty("direction").GetString() == "正转").GetProperty("time_s").GetDouble();
    double expectedReverseTime = expectedPeaks.Single(value => value.GetProperty("direction").GetString() == "反转").GetProperty("time_s").GetDouble();
    double expectedGate = record.GetProperty("whole_pair_gate_db").GetDouble();

    maximumScoreError = Math.Max(maximumScoreError, Math.Abs(branch.ForwardBasePeak.ScoreDb - expectedForwardScore));
    maximumScoreError = Math.Max(maximumScoreError, Math.Abs(branch.ReverseBasePeak.ScoreDb - expectedReverseScore));
    maximumScoreError = Math.Max(maximumScoreError, Math.Abs(branch.GatePeak.ScoreDb - expectedGate));
    maximumTimeError = Math.Max(maximumTimeError, Math.Abs(branch.ForwardBasePeak.PeakSeconds - expectedForwardTime));
    maximumTimeError = Math.Max(maximumTimeError, Math.Abs(branch.ReverseBasePeak.PeakSeconds - expectedReverseTime));

    if (evaluation.IsNg)
        detectedTargets++;
    Console.WriteLine(key + " | " + evaluation.ResultText + " | " + evaluation.DetailText);

    if (key == "20260825_153652")
    {
        imageEvaluation = evaluation;
        imageForward = forwardPath;
        imageReverse = reversePath;
    }
}

Require(detectedTargets == records.GetArrayLength(), "目标NG未全部检出：" + detectedTargets + "/" + records.GetArrayLength());
Require(maximumScoreError < 1e-6, "C#与Python峰值误差过大：" + maximumScoreError.ToString("G17", CultureInfo.InvariantCulture));
Require(maximumTimeError < 1e-9, "C#与Python峰值时刻误差过大：" + maximumTimeError.ToString("G17", CultureInfo.InvariantCulture));

(string periodicForwardPath, string periodicReversePath) = ResolvePair(capturedFiles, "20260827_140908");
TransientRuleEvaluation periodicEvaluation = Evaluate(periodicForwardPath, periodicReversePath);
Require(periodicEvaluation.IsNg, "140908应由正式周期擦碰规则判为NG。 ");
Require(!periodicEvaluation.LegacyTransientIsNg, "140908不应被记录为原三个突变分支命中。 ");
Require(periodicEvaluation.PeriodicRule.Triggered, "140908周期擦碰分支未命中。 ");
Require(periodicEvaluation.PeriodicRule.Reverse.Triggered, "140908反转周期擦碰特征未命中。 ");
Require(periodicEvaluation.DisplaySummaryText == "拦截：周期擦碰规则" + Environment.NewLine + "反转 · 2-4 kHz",
    "140908界面摘要未按两行显示周期擦碰规则。 ");
Require(Math.Abs(periodicEvaluation.PeriodicRule.Reverse.PeakToMedianDb - 31.159648761469146) < 1e-6,
    "140908周期峰强度与Python基准不一致。 ");
Require(Math.Abs(periodicEvaluation.PeriodicRule.Reverse.PeakFraction - 0.33276591600458016) < 1e-9,
    "140908周期峰占比与Python基准不一致。 ");
Require(Math.Abs(periodicEvaluation.PeriodicRule.Reverse.Autocorrelation - 0.800317088738297) < 1e-9,
    "140908周期自相关与Python基准不一致。 ");
Require(Math.Abs(periodicEvaluation.PeriodicRule.Reverse.PeakFrequencyHz - 12.567324955116696) < 1e-9,
    "140908周期频率与Python基准不一致。 ");

(string legacyForwardPath, string legacyReversePath) = ResolvePair(capturedFiles, "20260827_152935");
TransientRuleEvaluation legacyEvaluation = Evaluate(legacyForwardPath, legacyReversePath);
Require(legacyEvaluation.IsNg && legacyEvaluation.LegacyTransientIsNg,
    "152935应继续由原突变分支直接判为NG。 ");
Require(legacyEvaluation.DisplaySummaryText.Contains(Environment.NewLine, StringComparison.Ordinal),
    "突变规则界面摘要应主动分为两行。 ");
Require(!legacyEvaluation.DisplaySummaryText.Contains("dB", StringComparison.OrdinalIgnoreCase)
    && legacyEvaluation.DisplaySummaryText.Length <= 64,
    "突变规则界面摘要仍包含冗长指标。 ");

(string shadowForwardPath, string shadowReversePath) = ResolvePair(capturedFiles, "20260827_155518");
TransientRuleEvaluation shadowEvaluation = Evaluate(shadowForwardPath, shadowReversePath);
Require(!shadowEvaluation.IsNg, "155518高频线谱当前仅影子运行，不应直接判为NG。 ");
Require(!shadowEvaluation.PeriodicRule.Triggered, "155518不应误触发周期擦碰分支。 ");
Require(shadowEvaluation.HighFrequencyShadow.Triggered, "155518持续高频线谱影子分支未命中。 ");
Require(shadowEvaluation.HighFrequencyShadow.Forward.Triggered, "155518正转高频线谱影子分支未命中。 ");
Require(shadowEvaluation.DisplaySummaryText == "正式规则通过" + Environment.NewLine + "高频线谱影子命中（不拦截）",
    "影子规则界面摘要不清楚。 ");
Require(Math.Abs(shadowEvaluation.HighFrequencyShadow.Forward.TonalPeakDb - 36.66536577332773) < 1e-6,
    "155518高频线谱强度与Python基准不一致。 ");
Require(shadowEvaluation.DetailText.Contains("仅记录，不参与NG", StringComparison.Ordinal),
    "155518结果明细未标明影子规则不参与NG判定。 ");

string outputFolder = Path.Combine(AppContext.BaseDirectory, "qa-output");
Directory.CreateDirectory(outputFolder);
Require(imageEvaluation != null, "缺少结果图样本。 ");
string imagePath = Path.Combine(outputFolder, "突变异音规则_回归样图.png");
await new TransientRuleImageWriter().WriteAsync(
    imagePath,
    Path.GetFileName(imageForward),
    Path.GetFileName(imageReverse),
    imageEvaluation!,
    CancellationToken.None);
RequireRuleImage(imagePath, "结果图");

string periodicImagePath = Path.Combine(outputFolder, "周期擦碰规则_140908.png");
await new TransientRuleImageWriter().WriteAsync(
    periodicImagePath,
    Path.GetFileName(periodicForwardPath),
    Path.GetFileName(periodicReversePath),
    periodicEvaluation,
    CancellationToken.None);
RequireRuleImage(periodicImagePath, "周期擦碰规则结果图");

string shadowImagePath = Path.Combine(outputFolder, "持续高频线谱影子_155518.png");
await new TransientRuleImageWriter().WriteAsync(
    shadowImagePath,
    Path.GetFileName(shadowForwardPath),
    Path.GetFileName(shadowReversePath),
    shadowEvaluation,
    CancellationToken.None);
RequireRuleImage(shadowImagePath, "持续高频线谱影子结果图");

string workbookPath = Path.Combine(outputFolder, "推理结果_字段回归.xlsx");
if (File.Exists(workbookPath))
    File.Delete(workbookPath);
XlsxResultWriter.AppendResult(
    workbookPath,
    "NG_规则拦截样本",
    "NG",
    "600",
    "A75",
    "回归",
    "NG",
    "未执行",
    string.Empty);
XlsxResultWriter.AppendResult(
    workbookPath,
    "NG_模型拦截样本",
    "NG",
    "600",
    "A75",
    "回归",
    "OK",
    "NG",
    "1.23");
XlsxResultWriter.AppendResult(
    workbookPath,
    "NG_规则拦截后模型仍执行样本",
    "NG",
    "600",
    "A75",
    "回归",
    "NG",
    "OK",
    "-0.88");
XlsxResultWriter.AppendResult(
    workbookPath,
    "OK_双通过样本",
    "OK",
    "600",
    "A75",
    "回归",
    "OK",
    "OK",
    "-1.23", "OK", "OK", "OK");
Require(XlsxResultWriter.SetManualReview(workbookPath, "NG_规则拦截样本", "NG"), "人工复判写入失败。 ");
List<string[]> workbookRows = ReadWorkbookRows(workbookPath);
Require(workbookRows.Count == 5, "结果表行数异常。 ");
Require(workbookRows[0].Length == 12
    && workbookRows[0][5] == "异常指数模型判定"
    && workbookRows[0][6] == "异常指数模型分数"
    && workbookRows[0][7] == "突变异音模型判定"
    && workbookRows[0][10] == "总判定",
    "结果表精简字段位置异常。 ");
Require(workbookRows[1].Length == 12
    && workbookRows[1][5] == "未执行"
    && workbookRows[1][10] == "NG"
    && workbookRows[1][11] == "NG",
    "规则NG时的总判定或人工复判写入异常。 ");
Require(workbookRows[2][5] == "NG" && workbookRows[2][10] == "NG",
    "模型NG时总判定没有变为NG。 ");
Require(workbookRows[3][5] == "OK" && workbookRows[3][6] == "-0.88" && workbookRows[3][10] == "NG",
    "规则NG后继续模型推理的结果或总判定异常。 ");
Require(workbookRows[4][5] == "OK" && workbookRows[4][10] == "OK",
    "规则与模型均OK时总判定异常。 ");

string legacyWorkbookPath = Path.Combine(dataRoot, "2026_08_27", "推理结果.xlsx");
if (File.Exists(legacyWorkbookPath))
{
    List<string[]> legacyRows = ReadWorkbookRows(legacyWorkbookPath);
    int legacyManualReviewColumn = legacyRows.Count == 0
        ? -1
        : Array.FindIndex(legacyRows[0], value => string.Equals(value, "人工复判", StringComparison.Ordinal));
    int legacyManualReviewCount = legacyManualReviewColumn < 0
        ? 0
        : legacyRows.Skip(1).Count(row => legacyManualReviewColumn < row.Length
            && !string.IsNullOrWhiteSpace(row[legacyManualReviewColumn]));
    string migratedWorkbookPath = Path.Combine(outputFolder, "推理结果_旧表迁移回归.xlsx");
    File.Copy(legacyWorkbookPath, migratedWorkbookPath, true);
    XlsxResultWriter.AppendResult(
        migratedWorkbookPath,
        "OK_旧表迁移新增样本",
        "OK",
        "600",
        "A75",
        "回归",
        "OK",
        "OK",
        "-0.88", "OK", "OK", "OK");
    List<string[]> migratedRows = ReadWorkbookRows(migratedWorkbookPath);
    Require(migratedRows.Count == legacyRows.Count + 1, "旧推理结果表迁移后历史行数变化。 ");
    Require(migratedRows[0].Length == 12 && migratedRows[0][10] == "总判定",
        "旧推理结果表没有迁移到精简字段。 ");
    Require(migratedRows[^1][0] == "OK_旧表迁移新增样本" && migratedRows[^1][10] == "OK",
        "旧推理结果表迁移后新增行异常。 ");
    int migratedManualReviewCount = migratedRows.Skip(1).Count(row => row.Length > 11 && !string.IsNullOrWhiteSpace(row[11]));
    Require(migratedManualReviewCount == legacyManualReviewCount, "旧推理结果表迁移后人工复判数据变化。 ");
}

Console.WriteLine("目标NG检出：" + detectedTargets + "/" + records.GetArrayLength());
Console.WriteLine("相对Python基准最大dB误差：" + maximumScoreError.ToString("G6", CultureInfo.InvariantCulture));
Console.WriteLine("相对Python基准最大时刻误差：" + maximumTimeError.ToString("G6", CultureInfo.InvariantCulture) + " s");
Console.WriteLine("回归样图：" + imagePath);
Console.WriteLine("140908周期规则图：" + periodicImagePath);
Console.WriteLine("155518高频线谱影子图：" + shadowImagePath);
Console.WriteLine("结果表精简字段、总判定与人工复判回归：通过");

if (fullOkScan)
{
    var okPairs = allFiles
        .Where(path => Path.GetFileName(path).Contains("人工复判OK", StringComparison.OrdinalIgnoreCase))
        .GroupBy(TimestampKey)
        .OrderBy(group => group.Key, StringComparer.Ordinal)
        .ToArray();
    Require(okPairs.Length == 629, "人工复判OK整组数量不是629：" + okPairs.Length);
    Require(okPairs.All(group => group.Count() == 2), "存在不完整的人工复判OK正反转组。 ");

    int ruleNgCount = 0;
    int periodicOnlyCount = 0;
    int shadowHitCount = 0;
    var ruleNgKeys = new List<string>();
    for (int index = 0; index < okPairs.Length; index++)
    {
        IGrouping<string, string> pair = okPairs[index];
        (string forwardPath, string reversePath) = ResolvePair(pair, pair.Key);
        TransientRuleEvaluation evaluation = Evaluate(forwardPath, reversePath);
        if (evaluation.IsNg)
        {
            ruleNgCount++;
            ruleNgKeys.Add(pair.Key + " | " + evaluation.DetailText);
        }
        if (evaluation.PeriodicRule.Triggered && !evaluation.LegacyTransientIsNg)
            periodicOnlyCount++;
        if (evaluation.HighFrequencyShadow.Triggered)
            shadowHitCount++;

        if ((index + 1) % 25 == 0 || index + 1 == okPairs.Length)
            Console.WriteLine("OK回归进度：" + (index + 1) + "/" + okPairs.Length + "，规则NG " + ruleNgCount);
    }

    string hitsPath = Path.Combine(outputFolder, "629组OK_规则NG明细.txt");
    File.WriteAllLines(hitsPath, ruleNgKeys);
    Require(ruleNgCount == 26, "冻结规则A在629组人工复判OK中的命中数变化：预期26，实际" + ruleNgCount);
    Require(periodicOnlyCount == 0, "周期擦碰正式分支新增OK过杀：" + periodicOnlyCount);
    Require(shadowHitCount == 0, "持续高频线谱影子分支在629组OK中命中：" + shadowHitCount);
    Console.WriteLine("629组人工复判OK：规则通过 " + (629 - ruleNgCount) + "/629，规则命中 " + ruleNgCount + "/629");
    Console.WriteLine("周期擦碰分支新增OK过杀：" + periodicOnlyCount + "/629；持续高频线谱影子命中：" + shadowHitCount + "/629");
    Console.WriteLine("注意：17/629是相对原模型新增误杀口径，规则单独命中为26/629。 ");
}

if (captureUi)
{
    Process? application = capturePid > 0
        ? Process.GetProcessById(capturePid)
        : Process.GetProcessesByName("BRCDAQdemo.Avalonia")
            .FirstOrDefault(process => process.MainWindowHandle != IntPtr.Zero);
    Require(application != null, "未找到正在运行的BRCDAQdemo窗口。 ");
    application!.Refresh();
    Require(application.MainWindowHandle != IntPtr.Zero, "指定的BRCDAQdemo进程尚未创建主窗口。 ");
    string screenshotPath = Path.Combine(outputFolder, "采集界面_布局回归.png");
    WindowCapture.SavePng(application!.MainWindowHandle, screenshotPath);
    Require(File.Exists(screenshotPath) && new FileInfo(screenshotPath).Length > 50_000, "采集界面截图未正确生成。 ");
    Console.WriteLine("采集界面截图：" + screenshotPath);
    string productionScreenshotPath = Path.Combine(outputFolder, "采集界面_1920x1080布局回归.png");
    WindowCapture.SavePngAtSize(application.MainWindowHandle, productionScreenshotPath, 1920, 1080);
    Require(File.Exists(productionScreenshotPath) && new FileInfo(productionScreenshotPath).Length > 50_000, "1920x1080界面截图未正确生成。 ");
    Console.WriteLine("1920x1080界面截图：" + productionScreenshotPath);
    string minimumScreenshotPath = Path.Combine(outputFolder, "采集界面_最小尺寸布局回归.png");
    WindowCapture.SavePngAtSize(application.MainWindowHandle, minimumScreenshotPath, 1080, 640);
    Require(File.Exists(minimumScreenshotPath) && new FileInfo(minimumScreenshotPath).Length > 50_000, "最小尺寸界面截图未正确生成。 ");
    Console.WriteLine("最小尺寸界面截图：" + minimumScreenshotPath);
}

Console.WriteLine("突变异音规则回归检查通过。 ");

internal static class WindowCapture
{
    private const uint DibRgbColors = 0;
    private const uint PwRenderFullContent = 2;

    public static void SavePng(IntPtr windowHandle, string outputPath)
    {
        if (!GetWindowRect(windowHandle, out Rect rect))
            throw new InvalidOperationException("无法读取窗口尺寸。 ");
        int width = rect.Right - rect.Left;
        int height = rect.Bottom - rect.Top;
        if (width <= 0 || height <= 0)
            throw new InvalidOperationException("窗口尺寸无效。 ");

        IntPtr screenDc = GetDC(IntPtr.Zero);
        IntPtr memoryDc = CreateCompatibleDC(screenDc);
        IntPtr bitmapHandle = CreateCompatibleBitmap(screenDc, width, height);
        IntPtr oldBitmap = SelectObject(memoryDc, bitmapHandle);
        try
        {
            if (!PrintWindow(windowHandle, memoryDc, PwRenderFullContent))
                throw new InvalidOperationException("PrintWindow未能捕获窗口。 ");

            var info = new BitmapInfo
            {
                Header = new BitmapInfoHeader
                {
                    Size = (uint)Marshal.SizeOf<BitmapInfoHeader>(),
                    Width = width,
                    Height = -height,
                    Planes = 1,
                    BitCount = 32,
                    Compression = 0,
                    SizeImage = (uint)(width * height * 4)
                }
            };
            byte[] pixels = new byte[width * height * 4];
            GCHandle pinned = GCHandle.Alloc(pixels, GCHandleType.Pinned);
            try
            {
                if (GetDIBits(memoryDc, bitmapHandle, 0, (uint)height, pinned.AddrOfPinnedObject(), ref info, DibRgbColors) == 0)
                    throw new InvalidOperationException("无法读取窗口截图像素。 ");
            }
            finally
            {
                pinned.Free();
            }

            for (int index = 3; index < pixels.Length; index += 4)
                pixels[index] = 255;
            using var bitmap = new SKBitmap(width, height, SKColorType.Bgra8888, SKAlphaType.Opaque);
            Marshal.Copy(pixels, 0, bitmap.GetPixels(), pixels.Length);
            using SKImage image = SKImage.FromBitmap(bitmap);
            using SKData encoded = image.Encode(SKEncodedImageFormat.Png, 95);
            using FileStream stream = File.Create(outputPath);
            encoded.SaveTo(stream);
        }
        finally
        {
            SelectObject(memoryDc, oldBitmap);
            DeleteObject(bitmapHandle);
            DeleteDC(memoryDc);
            ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    public static void SavePngAtSize(IntPtr windowHandle, string outputPath, int width, int height)
    {
        if (!GetWindowRect(windowHandle, out Rect original))
            throw new InvalidOperationException("无法读取窗口原始尺寸。 ");
        try
        {
            if (!MoveWindow(windowHandle, original.Left, original.Top, width, height, true))
                throw new InvalidOperationException("无法调整窗口尺寸。 ");
            Thread.Sleep(500);
            SavePng(windowHandle, outputPath);
        }
        finally
        {
            MoveWindow(
                windowHandle,
                original.Left,
                original.Top,
                original.Right - original.Left,
                original.Bottom - original.Top,
                true);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public uint Size;
        public int Width;
        public int Height;
        public ushort Planes;
        public ushort BitCount;
        public uint Compression;
        public uint SizeImage;
        public int XPelsPerMeter;
        public int YPelsPerMeter;
        public uint ClrUsed;
        public uint ClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfo
    {
        public BitmapInfoHeader Header;
        public uint Colors;
    }

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr windowHandle, out Rect rect);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr windowHandle);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr windowHandle, IntPtr deviceContext);

    [DllImport("user32.dll")]
    private static extern bool PrintWindow(IntPtr windowHandle, IntPtr deviceContext, uint flags);

    [DllImport("user32.dll")]
    private static extern bool MoveWindow(IntPtr windowHandle, int x, int y, int width, int height, bool repaint);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr deviceContext);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleBitmap(IntPtr deviceContext, int width, int height);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr deviceContext, IntPtr gdiObject);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr gdiObject);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr deviceContext);

    [DllImport("gdi32.dll")]
    private static extern int GetDIBits(
        IntPtr deviceContext,
        IntPtr bitmap,
        uint startScan,
        uint scanLines,
        IntPtr bits,
        ref BitmapInfo bitmapInfo,
        uint usage);
}
