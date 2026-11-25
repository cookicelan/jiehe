using Jiehe.Algocade.Core.Models;

namespace Jiehe.Algocade.Desktop.ViewModels;

public sealed partial class MainWindowViewModel
{
    private bool detectionEnabled = true;
    private string detectionParameterVersion = "试运行-未标定";
    private double detectionMinDuration, detectionMaxDuration = .3, detectionMinFrequency = 50, detectionMaxFrequency = 100,
        detectionMinArea, detectionMaxArea = 10, detectionEventGap = .05;
    public bool DetectionEnabled { get => detectionEnabled; set { if (Set(ref detectionEnabled, value)) Changed(nameof(DetectionModeText)); } }
    public string DetectionParameterVersion { get => detectionParameterVersion; set { if (Set(ref detectionParameterVersion, value)) Changed(nameof(DetectionModeText)); } }
    public double DetectionMinDuration { get => detectionMinDuration; set => Set(ref detectionMinDuration, value); }
    public double DetectionMaxDuration { get => detectionMaxDuration; set => Set(ref detectionMaxDuration, value); }
    public double DetectionMinFrequency { get => detectionMinFrequency; set => Set(ref detectionMinFrequency, value); }
    public double DetectionMaxFrequency { get => detectionMaxFrequency; set => Set(ref detectionMaxFrequency, value); }
    public double DetectionMinArea { get => detectionMinArea; set => Set(ref detectionMinArea, value); }
    public double DetectionMaxArea { get => detectionMaxArea; set => Set(ref detectionMaxArea, value); }
    public double DetectionEventGap { get => detectionEventGap; set => Set(ref detectionEventGap, value); }
    public string DetectionModeText => DetectionEnabled ? "二次判定已启用 · " + DetectionParameterVersion + " · 0/1次事件OK，≥2次NG" : "二次判定已关闭 · 沿用原模型口径";
    private void InitializeDetectionSettings(DetectionSettings value)
    {
        DetectionEnabled = value.Enabled; DetectionParameterVersion = value.ParameterVersion;
        DetectionMinDuration = value.MinDurationSeconds; DetectionMaxDuration = value.MaxDurationSeconds;
        DetectionMinFrequency = value.MinFrequencyPercent; DetectionMaxFrequency = value.MaxFrequencyPercent;
        DetectionMinArea = value.MinAreaPercent; DetectionMaxArea = value.MaxAreaPercent; DetectionEventGap = value.EventGapSeconds;
    }
    private DetectionSettings SnapshotDetectionSettings() => new()
    {
        Enabled = DetectionEnabled, ParameterVersion = DetectionParameterVersion, MinDurationSeconds = DetectionMinDuration,
        MaxDurationSeconds = DetectionMaxDuration, MinFrequencyPercent = DetectionMinFrequency, MaxFrequencyPercent = DetectionMaxFrequency,
        MinAreaPercent = DetectionMinArea, MaxAreaPercent = DetectionMaxArea, EventGapSeconds = DetectionEventGap
    };
}
