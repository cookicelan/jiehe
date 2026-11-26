using Avalonia.Media;
using Avalonia.Media.Imaging;
using Jiehe.Algocade.Core;
using Jiehe.Algocade.Core.Models;
using Jiehe.Algocade.Core.Services;

namespace Jiehe.Algocade.Desktop.ViewModels;

public enum StationRunStage { Idle,Ready,Connecting,Preparing,WaitingMotor,WaitingReplacement,SlidingIn,Clamping,Probing,Settling,Stabilizing,ForwardWaiting,ForwardCapturing,ForwardAnalyzing,Changeover,ReverseCapturing,ReverseAnalyzing,AnalyzingAndReturning,RetractingProbe,Unclamping,SlidingOut,Completing,Complete,Stopping,Stopped,Fault,WaitingStationSwitch }

public sealed class DirectionViewModel(string title) : ObservableObject, IDisposable
{
    private Bitmap? original, overlay;
    private int selectedImage = 1;
    private string imageStatus = "待采集", detail = "尚无数据", scope = "";
    private string detectionSummary = "二次判定：待采集", detectionDetails = "尚无检测框";
    public string DetectionSummary { get => detectionSummary; private set => Set(ref detectionSummary, value); }
    public string DetectionDetails { get => detectionDetails; private set => Set(ref detectionDetails, value); }
    public string Title { get; } = title;
    public IReadOnlyList<string> ImageOptions { get; } = ["原始图", "推理图"];
    public int SelectedImage { get => selectedImage; set { if (Set(ref selectedImage, value)) Changed(nameof(Image)); } }
    public Bitmap? OriginalImage => original;
    public Bitmap? OverlayImage => overlay;
    public Bitmap? Image => SelectedImage == 0 ? original : overlay;
    public string ImageStatus { get => imageStatus; private set => Set(ref imageStatus, value); }
    public string Detail { get => detail; private set { if (Set(ref detail, value)) Changed(nameof(DetailTooltip)); } }
    public string Scope { get => scope; private set { if (Set(ref scope, value)) Changed(nameof(DetailTooltip)); } }
    public string DetailTooltip => Detail + Environment.NewLine + Scope;
    public bool? Passed { get; private set; }
    public void ResetCycle() { ClearImages(); Passed=null; Scope=""; ImageStatus="待采集"; Detail="尚无数据"; DetectionSummary="二次判定：待采集"; DetectionDetails="尚无检测框"; }
    public void BeginCapture()
    {
        ClearImages(); Passed=null; Scope = ""; ImageStatus = "采集中"; Detail = "等待本次波形、图片和工程结果";
        DetectionSummary="二次判定：等待检测框"; DetectionDetails="本轮尚未完成检测";
    }
    public void Complete(CaptureResult result, CaptureTiming? timing)
    {
        var nextOriginal = new Bitmap(result.OriginalImage);
        Bitmap nextOverlay;
        try { nextOverlay = new Bitmap(result.OverlayImage); }
        catch { nextOriginal.Dispose(); throw; }
        ClearImages(); original = nextOriginal; overlay = nextOverlay;
        Changed(nameof(OriginalImage)); Changed(nameof(OverlayImage)); Changed(nameof(Image));
        Scope = result.ScopeId;
        Passed=result.Passed; ImageStatus = "时频图：" + (result.Passed ? "OK" : "NG") + " · 已保存";
        if(result.Detection is {} review)
        {
            DetectionSummary = review.SecondaryApplied
                ? $"原始框 {review.NormalizedBoxes.Length} → 超限框 {review.Candidates.Count(c=>c.Accepted)} → 融合后NG框 {review.NgBoxCount} · 原框超上限 {review.UpperLimitNgCount} → 二次判定 {(review.Passed?"OK":"NG")}"
                : $"原始框 {review.NormalizedBoxes.Length} · 二次判定已关闭 · 原模型{(review.Passed?"OK":"NG")}";
            DetectionDetails = review.Reason + Environment.NewLine +
                string.Join(Environment.NewLine, review.Candidates.Select(c=>$"原框{c.BoxIndex+1}：宽{c.WidthPixels:0.###}像素；长{c.LengthPixels:0.###}像素；面积{c.AreaPixels:0.###}像素²；{c.Reason}")) + Environment.NewLine +
                string.Join(Environment.NewLine, review.MergedGroups.Select((g,i)=>$"融合框{i+1}：来自原框{string.Join(",",g.SourceBoxIndices.Select(index=>index+1))}"));
        }
        else { DetectionSummary="二次判定：未提供检测框"; DetectionDetails="当前结果仅含原模型判定"; }
        Detail = $"{DateTime.Now:HH:mm:ss} · {result.Samples}点 / {result.SampleRate:0}Hz" +
            (timing is null ? "" : $" · 接收 {timing.WaveformWallMs:F0}ms · 全部 {timing.CompleteAndFlushMs:F0}ms") +
            (result.Detection is { } detection ? " · " + detection.Reason : "");
    }
    public void Fail(string message, bool cancelled)
    { ImageStatus = cancelled ? "已取消" : "本次异常"; Detail = message; DetectionSummary="二次判定：未完成"; DetectionDetails=message; }
    private void ClearImages()
    {
        var previousOriginal = original; var previousOverlay = overlay; original = overlay = null;
        Changed(nameof(OriginalImage)); Changed(nameof(OverlayImage)); Changed(nameof(Image));
        previousOriginal?.Dispose(); previousOverlay?.Dispose();
    }
    public void Dispose() => ClearImages();
}

public sealed class StationViewModel(StationId station) : ObservableObject, IDisposable
{
    private bool selected, connected, capturing;
    private string identity = "等待采集", connection = "未连接", audio = "当前静音", timing = "尚未采集";
    private double[] waveform = [];
    private double waveformSeconds;
    private int completed;
    private StationRunStage runStage;
    private SvmResult? svm;
    private bool analysisPending, cycleActive, cycleFailed;
    public string AnalysisId { get; private set; }="";
    public StationId Station { get; } = station;
    public string Title => Station == StationId.A ? "A 工位 / CH0" : "B 工位 / CH1";
    public DirectionViewModel Forward { get; } = new("正转时频图");
    public DirectionViewModel Reverse { get; } = new("反转时频图");
    public bool IsSelected { get => selected; private set { if (Set(ref selected, value)) Changed(nameof(PanelBrush)); } }
    public bool IsConnected { get => connected; private set { if (Set(ref connected, value)) BadgeChanged(); } }
    public bool IsCapturing { get => capturing; private set { if (Set(ref capturing, value)) BadgeChanged(); } }
    public StationRunStage RunStage {get=>runStage;private set{if(Set(ref runStage,value))BadgeChanged();}}
    public void SetRunStage(StationRunStage value)=>RunStage=value;
    public string StageText => RunStage switch
    {
        StationRunStage.Ready=>"待开始",StationRunStage.Connecting=>"连接中",StationRunStage.Preparing=>"采集准备中",
        StationRunStage.WaitingMotor=>"等待电机在位",StationRunStage.WaitingReplacement=>"等待换件",StationRunStage.SlidingIn=>"横移进位中",
        StationRunStage.Clamping=>"夹紧中",StationRunStage.Probing=>"顶针进位中",StationRunStage.Settling=>"工作位后等待",
        StationRunStage.ForwardWaiting=>"正转采集前等待",
        StationRunStage.WaitingStationSwitch=>"等待工位切换",
        StationRunStage.Stabilizing=>"传感器判稳中",StationRunStage.ForwardCapturing=>"正转采集监听中",StationRunStage.ForwardAnalyzing=>"正转分析中",
        StationRunStage.Changeover=>"等待反转中",StationRunStage.ReverseCapturing=>"反转采集监听中",StationRunStage.ReverseAnalyzing=>"反转分析中",
        StationRunStage.AnalyzingAndReturning=>"分析/回原中",
        StationRunStage.RetractingProbe=>"顶针回原中",StationRunStage.Unclamping=>"夹紧松开中",StationRunStage.SlidingOut=>"横移回原中",
        StationRunStage.Completing=>"等待分析收尾",StationRunStage.Complete=>"已完成",StationRunStage.Stopping=>"停止中",
        StationRunStage.Stopped=>"已停止",StationRunStage.Fault=>"异常",_=>"待机"
    };
    public string Result
    {
        get
        {
            if(!cycleActive)return StageText;
            string verdict=InspectionDecision.Combine(Forward.Passed,Reverse.Passed,svm);
            if(verdict=="NG")return verdict;
            if(cycleFailed||svm?.Error is not null)return "未判定";
            if(verdict=="OK")return verdict;
            return analysisPending?"分析中":StageText;
        }
    }
    public string SvmText => "综合指标分类："+(svm?.Error is not null?"异常":svm?.Passed is not null?
        (string.IsNullOrEmpty(svm.Detail)?(svm.Passed==true?"OK":"NG"):svm.Detail):analysisPending?"推理中":cycleFailed?"未完成":"待推理");
    public IBrush SvmBrush=>svm?.Error is not null?Brushes.DarkGoldenrod:svm?.Passed==false?Brushes.Firebrick:svm?.Passed==true?Brushes.SeaGreen:Brushes.SlateGray;
    public IBrush ResultBrush => Result=="OK"?Brushes.SeaGreen:Result=="NG"?Brushes.Firebrick:Result=="未判定"?Brushes.DarkGoldenrod:RunStage switch
    {
        StationRunStage.Fault=>Brushes.Firebrick,
        StationRunStage.Complete or StationRunStage.ForwardCapturing or StationRunStage.ReverseCapturing=>Brushes.SeaGreen,
        StationRunStage.Ready or StationRunStage.Connecting=>Brushes.SteelBlue,
        StationRunStage.Idle or StationRunStage.Stopped=>Brushes.SlateGray,_=>Brushes.DarkGoldenrod
    };
    public IBrush PanelBrush => IsSelected ? Brushes.SteelBlue : Brushes.LightSlateGray;
    public string Identity { get => identity; private set => Set(ref identity, value); }
    public string Connection { get => StageText+" · "+connection; private set {if(Set(ref connection,value))Changed(nameof(Connection));} }
    public string AudioStatus { get => audio; private set => Set(ref audio, value); }
    public string TimeSpanText { get => timing; private set => Set(ref timing, value); }
    public double[] Waveform { get => waveform; private set {if(Set(ref waveform,value)){Changed(nameof(WaveformRange));Changed(nameof(WaveformScaleText));}} }
    public double WaveformRange=>Jiehe.Algocade.Core.Services.LiveWaveformPreview.DisplayRange(Waveform);
    public string WaveformScaleText=>$"±{WaveformRange:G3} g";
    public double WaveformSeconds { get=>waveformSeconds;private set=>Set(ref waveformSeconds,value); }
    public string WaveformStartText=>"0 s";
    public string WaveformMiddleText=>$"{LiveWaveformPreview.WindowSeconds/2:0.###} s";
    public string WaveformEndText=>$"{LiveWaveformPreview.WindowSeconds:0.###} s";
    public int Completed { get => completed; private set => Set(ref completed, value); }
    public DirectionViewModel Direction(MotorDirection value) => value == MotorDirection.Forward ? Forward : Reverse;
    private void BadgeChanged() { Changed(nameof(Result)); Changed(nameof(ResultBrush)); Changed(nameof(StageText)); Changed(nameof(Connection)); Changed(nameof(SvmText)); Changed(nameof(SvmBrush)); }
    public void BeginCycle(string id)
    { AnalysisId=id;cycleActive=true;cycleFailed=analysisPending=false;svm=null;Forward.ResetCycle();Reverse.ResetCycle();BadgeChanged(); }
    public void BeginSvm() { analysisPending=true;BadgeChanged(); }
    public bool ApplyAnalysis(string id,SvmResult result)
    {if(id!=AnalysisId)return false;svm=result;analysisPending=false;BadgeChanged();return true;}
    public void FailCycle() {cycleFailed=true;BadgeChanged();}
    public void StartSession() { Waveform = []; WaveformSeconds=0; }
    public void Refresh(bool isSelected, bool isConnected, string state, bool listening, double[]? samples = null,double? seconds=null)
    {
        IsSelected = isSelected; IsConnected = isConnected; Connection = state;
        AudioStatus = listening ? "● 当前听音" : "当前静音";
        if (samples is not null) Waveform = samples;
        if(seconds.HasValue)WaveformSeconds=seconds.Value;
    }
    public void BeginCapture(MotorDirection direction, string serial)
    { IsCapturing = true; Identity = serial; Direction(direction).BeginCapture(); BadgeChanged(); }
    public void Complete(CaptureResult result, CaptureTiming? timing, MotorDirection direction)
    {
        Completed++; Direction(direction).Complete(result, timing);
        TimeSpanText = timing is null ? "数据已保存" : $"最近分段：采集 {timing.TriggerToWaveformMs:F0}ms · 分析完成 {timing.AnalysisCompleteMs:F0}ms · 落盘 {timing.CompleteAndFlushMs:F0}ms";
        BadgeChanged();
    }
    public void Fail(MotorDirection direction, string message, bool cancelled) => Direction(direction).Fail(message, cancelled);
    public void EndCapture() => IsCapturing = false;
    public void Dispose() { Forward.Dispose(); Reverse.Dispose(); }
}
