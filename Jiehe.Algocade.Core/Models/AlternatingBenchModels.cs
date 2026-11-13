using Jiehe.Algocade.Core.Services;

namespace Jiehe.Algocade.Core.Models;

public sealed record StationBenchTiming(int Round, StationId Station, double ConnectionMs, double TotalMs,
    IReadOnlyList<CaptureTiming> Segments, BenchSnapshot Metrics, string DiagnosticDirectory, bool Complete, string? Error)
{
    public double? AcquisitionMs { get; init; }
    public double? AnalysisCompleteMs { get; init; }
    public double? CompleteAndFlushMs { get; init; }
    public double? ChangeoverMs { get; init; }
    public bool MotionEnabled { get; init; }
    public double? MotionStartedMs { get; init; }
    public double? WorkConfirmedMs { get; init; }
    public double? HomeConfirmedMs { get; init; }
    public string StabilityAtCapture { get; init; }="未记录";
}
public sealed record BenchRoundTiming(int Round, DateTimeOffset Started, double TotalMs,
    StationBenchTiming? Left, StationBenchTiming? Right, bool Complete, bool Cancelled, string? Error);
