using Jiehe.Algocade.Core.Models;

namespace Jiehe.Algocade.Desktop.ViewModels;

public sealed partial class MainWindowViewModel
{
    private bool detectionEnabled = true;
    private double detectionWidth = 60, detectionLength = 128, detectionArea = 15000;
    private int detectionNgCount = 2;
    private double? detectionMaxWidth, detectionMaxLength, detectionMaxArea;
    public bool DetectionEnabled { get => detectionEnabled; set { if (Set(ref detectionEnabled, value)) Changed(nameof(DetectionModeText)); } }
    public double DetectionWidth { get => detectionWidth; set => Set(ref detectionWidth, value); }
    public double DetectionLength { get => detectionLength; set => Set(ref detectionLength, value); }
    public double DetectionArea { get => detectionArea; set => Set(ref detectionArea, value); }
    public double? DetectionMaxWidth { get => detectionMaxWidth; set => Set(ref detectionMaxWidth,value); }
    public double? DetectionMaxLength { get => detectionMaxLength; set => Set(ref detectionMaxLength,value); }
    public double? DetectionMaxArea { get => detectionMaxArea; set => Set(ref detectionMaxArea,value); }
    public int DetectionNgCount { get => detectionNgCount; set { if(Set(ref detectionNgCount,value)) Changed(nameof(DetectionModeText)); } }
    public string DetectionModeText => DetectionEnabled ? $"原始NG框任一尺寸超过上限直接NG；否则融合后NG框达到{DetectionNgCount}个判NG" : "二次判定已关闭 · 沿用原模型口径";
    private void InitializeDetectionSettings(DetectionSettings value)
    {
        DetectionEnabled=value.Enabled; DetectionWidth=value.WidthPixels; DetectionLength=value.LengthPixels;
        DetectionArea=value.AreaPixels; DetectionNgCount=value.NgBoxCount;
        DetectionMaxWidth=value.MaxWidthPixels;DetectionMaxLength=value.MaxLengthPixels;DetectionMaxArea=value.MaxAreaPixels;
    }
    private DetectionSettings SnapshotDetectionSettings() => new()
    {
        Enabled=DetectionEnabled, WidthPixels=DetectionWidth, LengthPixels=DetectionLength, AreaPixels=DetectionArea, NgBoxCount=DetectionNgCount,
        MaxWidthPixels=DetectionMaxWidth,MaxLengthPixels=DetectionMaxLength,MaxAreaPixels=DetectionMaxArea
    };
}
