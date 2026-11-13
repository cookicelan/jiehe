namespace Jiehe.Algocade.Core.Models;

public static class InspectionDecision
{
    public static string Combine(bool? forward, bool? reverse, SvmResult? svm)
    {
        if (forward == false || reverse == false || svm is { Error: null, Passed: false }) return "NG";
        if (svm?.Error is not null) return "未判定";
        return forward == true && reverse == true && svm?.Passed == true ? "OK" : "分析中";
    }
}

public sealed record StationReportContext(string StorageRoot, DateTimeOffset Started, CaptureLabels Labels, string DataName);
public sealed record StationAnalysisRequest(string CycleId, StationId Station, CaptureResult Forward, CaptureResult Reverse)
{
    public StationReportContext? Report { get; init; }
    public SvmInputSettings SvmInput { get; init; } = new();
}
public sealed record StationAnalysisResult(StationAnalysisRequest Request, SvmResult Svm, double ElapsedMs)
{
    public bool Cancelled { get; init; }
    public string Verdict => InspectionDecision.Combine(Request.Forward.Passed, Request.Reverse.Passed, Svm);
}
