using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Jiehe.Algocade.Core;
using Jiehe.Algocade.Core.Models;
using Jiehe.Algocade.Core.Services;

namespace Jiehe.Algocade.Desktop.ViewModels;

public sealed class DirectionViewModel(string title) : ObservableObject, IDisposable
{
    public string Title { get; } = title;
    private Bitmap? image;
    private ImageFrame? source;
    private string imageStatus = "待采集", svmStatus = "待结果";
    public Bitmap? Image { get => image; private set => Set(ref image, value); }
    public string ImageStatus { get => imageStatus; private set => Set(ref imageStatus, value); }
    public string SvmStatus { get => svmStatus; private set => Set(ref svmStatus, value); }
    public string SvmDetail { get; private set; } = "正反转联合模型";
    public void Refresh(DirectionState state, MotorCycle cycle)
    {
        ImageStatus = state.ImageStatus;
        SvmStatus = !cycle.Settings.FullAnalysis ? "未启用" : cycle.Svm?.Error is not null ? "异常"
            : cycle.Svm?.Passed is bool passed ? (passed ? "OK" : "NG") : cycle.SvmQueued ? "分析中" : "待结果";
        SvmDetail = cycle.Svm?.Error ?? (cycle.Svm?.Score is double score ? $"联合分数 {score:0.000} · {cycle.Svm.Detail}" : "正反转联合模型"); Changed(nameof(SvmDetail));
        var next = state.Overlay ?? state.Original;
        if (ReferenceEquals(next, source)) return;
        source = next;
        var previous = Image;
        Image = next is null ? null : Decode(next);
        previous?.Dispose();
    }
    public static Bitmap Decode(ImageFrame frame)
    {
        var image = new WriteableBitmap(new PixelSize(frame.Width, frame.Height), new Vector(96, 96),
            frame.PixelFormat == "Rgba32" ? PixelFormat.Rgba8888 : PixelFormat.Bgra8888, AlphaFormat.Unpremul);
        using var pixels = image.Lock();
        for (int row = 0; row < frame.Height; row++)
            System.Runtime.InteropServices.Marshal.Copy(frame.Pixels, row * frame.Stride, pixels.Address + row * pixels.RowBytes, frame.Width * 4);
        return image;
    }
    public void Reset()
    {
        source = null; var previous = Image; Image = null; previous?.Dispose(); ImageStatus = "待采集"; SvmStatus = "待结果";
    }
    public void Dispose() => Image?.Dispose();
}

public sealed class StationViewModel(StationId station) : ObservableObject, IDisposable
{
    public StationId Station { get; } = station;
    public string Title => Station == StationId.A ? "A 工位 / CH1" : "B 工位 / CH2";
    public DirectionViewModel Forward { get; } = new("正转时频图");
    public DirectionViewModel Reverse { get; } = new("反转时频图");
    private string identity = "等待新产品", result = "待检测", audio = "当前静音", stability = "数据不足", span = "时间 / s";
    private double[] waveform = [];
    private string? cycleId;
    public string Identity { get => identity; private set => Set(ref identity, value); }
    public string Result { get => result; private set { if (Set(ref result, value)) Changed(nameof(ResultBrush)); } }
    public IBrush ResultBrush => Result == "OK" ? Brushes.SeaGreen : Result == "NG" || Result == "未判定" ? Brushes.IndianRed : Result == "分析中" ? Brushes.DarkGoldenrod : Brushes.DodgerBlue;
    public string AudioStatus { get => audio; private set => Set(ref audio, value); }
    public string Stability { get => stability; private set => Set(ref stability, value); }
    public string TimeSpanText { get => span; private set => Set(ref span, value); }
    public double[] Waveform { get => waveform; private set => Set(ref waveform, value); }
    public void Refresh(InspectionCoordinator coordinator, StabilityMonitor monitor, StationId? listening)
    {
        AudioStatus = listening == Station ? "● 当前听音" : "当前静音";
        Stability = "判稳记录：" + monitor.GetStatus(Station);
        var cycle = coordinator.GetCurrent(Station);
        if (cycle is null) return;
        if (cycleId != cycle.Id) { Forward.Reset(); Reverse.Reset(); cycleId = cycle.Id; }
        Identity = $"{cycle.Settings.Line} · {cycle.Settings.Series} · {cycle.Settings.MotorModel}  |  {cycle.Started:MM-dd HH:mm:ss}";
        Result = cycle.Verdict;
        Forward.Refresh(cycle.Forward, cycle); Reverse.Refresh(cycle.Reverse, cycle);
        var activeDirection = cycle.Reverse.RunId.Length > 0 ? cycle.Reverse : cycle.Forward;
        if (activeDirection.RunId.Length > 0) Stability = "采集开始时：" + activeDirection.StabilityAtStart;
        var data = coordinator.Preview(Station);
        Waveform = data.Samples;
        TimeSpanText = $"时间 / s · 显示跨度 {data.Seconds:0.000}";
    }
    public void Dispose() { Forward.Dispose(); Reverse.Dispose(); }
}
