namespace Jiehe.Algocade.Core.Models;

public enum StationId { A, B }
public enum CapturePart { Signal, OriginalImage, OverlayImage, Prediction }
public enum PlcEventKind { ProductArrived, ContactConfirmed, ForwardStarted, Changeover, ReverseStarted, TestEnded }
public sealed record ProductionSettings(string Line = "01线", string Series = "默认系列", string MotorModel = "默认型号",
    bool FullAnalysis = true, double ChangeoverSeconds = 2);
public sealed record PlcEvent(string SourceSession, ulong Sequence, StationId Station, PlcEventKind Kind, string CycleKey);
public sealed record SignalFrame(StationId Station, string RunId, string ScopeId, string Generation,
    long StartIndex, double SampleRate, double[] Samples, bool Replace, bool Starts, bool Ends, string Unit);
public sealed record ImageFrame(int Width, int Height, int Stride, string PixelFormat, byte[] Pixels);
public sealed record CaptureFrame(StationId Station, string RunId, string ScopeId, CapturePart Part,
    bool Starts, bool Ends, SignalFrame? Signal = null, ImageFrame? Image = null, bool? Passed = null,
    bool PredictionPresent = false, string Generation = "");
public sealed record SvmResult(bool? Passed, double? Score = null, string Detail = "", string? Error = null)
{
    public double[] Thresholds { get; init; } = [];
}
public sealed record DirectionRecord(string ScopeId, string Direction, int Points, double SampleRate,
    bool? ImagePassed, bool ImageComplete, string? Error, string StabilityAtStart = "未记录");
public sealed record InspectionRecord(string Id, string CycleKey, StationId Station, DateTimeOffset Started,
    ProductionSettings Settings, string RunId, DirectionRecord? Forward, DirectionRecord? Reverse,
    SvmResult? Svm, string Verdict, bool MechanicalEnded, string? Error, long Revision = 0);

public sealed class DirectionState(MotorDirection direction)
{
    public MotorDirection Direction { get; } = direction;
    public string RunId { get; internal set; } = "";
    public string ScopeId { get; internal set; } = "";
    public double[] Samples { get; internal set; } = [];
    public double SampleRate { get; internal set; }
    public string StabilityAtStart { get; internal set; } = "未记录";
    public bool WaveformComplete { get; internal set; }
    public bool? ImagePassed { get; internal set; }
    public bool PredictionEnded { get; internal set; }
    public bool OriginalEnded { get; internal set; }
    public bool OverlayEnded { get; internal set; }
    public ImageFrame? Original { get; internal set; }
    public ImageFrame? Overlay { get; internal set; }
    public string? Error { get; internal set; }
    public bool AnalysisComplete => PredictionEnded && OriginalEnded && OverlayEnded && ImagePassed.HasValue
        && Original is not null && Overlay is not null;
    public string ImageStatus => Error is not null ? "异常" : AnalysisComplete ? (ImagePassed == true ? "OK" : "NG")
        : WaveformComplete ? "分析中" : ScopeId.Length > 0 ? "采集中" : "待采集";
    public TaskCompletionSource WaveformReady { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal List<double> Collecting { get; } = [];
    internal Dictionary<CapturePart, (bool Started, bool Ended)> Boundaries { get; } = [];
    internal Dictionary<CapturePart, string> PartGenerations { get; } = [];
    internal string Generation { get; set; } = "";
    internal long NextIndex { get; set; }
}

public sealed class MotorCycle(string id, string cycleKey, StationId station, DateTimeOffset started, ProductionSettings settings)
{
    private long revision;
    public string Id { get; } = id;
    public string CycleKey { get; } = cycleKey;
    public StationId Station { get; } = station;
    public DateTimeOffset Started { get; } = started;
    public ProductionSettings Settings { get; } = settings;
    public DirectionState Forward { get; } = new(MotorDirection.Forward);
    public DirectionState Reverse { get; } = new(MotorDirection.Reverse);
    public SvmResult? Svm { get; internal set; }
    public bool SvmQueued { get; internal set; }
    public bool MechanicalEnded { get; internal set; }
    public string? Error { get; internal set; }
    public bool BackgroundComplete => Error is not null ||
        (Forward.AnalysisComplete || Forward.Error is not null) && (Reverse.AnalysisComplete || Reverse.Error is not null)
        && (!Settings.FullAnalysis || Svm is not null);
    public string Verdict => Error is not null || Forward.Error is not null || Reverse.Error is not null || Svm?.Error is not null
        ? "未判定" : !Settings.FullAnalysis ? "仅采集"
        : Forward.WaveformComplete && Reverse.WaveformComplete && Forward.AnalysisComplete && Reverse.AnalysisComplete && Svm?.Passed is not null
            ? (Forward.ImagePassed == true && Reverse.ImagePassed == true && Svm.Passed == true ? "OK" : "NG")
            : MechanicalEnded ? "分析中" : "检测中";
    public DirectionState Direction(MotorDirection direction) => direction == MotorDirection.Forward ? Forward : Reverse;
    public InspectionRecord Snapshot() => new(Id, CycleKey, Station, Started, Settings, Forward.RunId,
        Record(Forward), Record(Reverse), Svm, Verdict, MechanicalEnded, Error, Interlocked.Increment(ref revision));
    private static DirectionRecord? Record(DirectionState value) => value.RunId.Length == 0 ? null
        : new(value.ScopeId, value.Direction.ToString(), value.Samples.Length, value.SampleRate, value.ImagePassed, value.AnalysisComplete, value.Error, value.StabilityAtStart);
}
