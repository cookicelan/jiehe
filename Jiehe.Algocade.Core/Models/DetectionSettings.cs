namespace Jiehe.Algocade.Core.Models;

public sealed record DetectionSettings
{
    public bool Enabled { get; init; } = true;
    public string ParameterVersion { get; init; } = "试运行-未标定";
    public double MinDurationSeconds { get; init; }
    public double MaxDurationSeconds { get; init; } = .30;
    public double MinFrequencyPercent { get; init; } = 50;
    public double MaxFrequencyPercent { get; init; } = 100;
    public double MinAreaPercent { get; init; }
    public double MaxAreaPercent { get; init; } = 10;
    public double EventGapSeconds { get; init; } = .05;
    public DetectionRules? ToRules()
    {
        Validate();
        return Enabled ? Rules() : null;
    }
    private DetectionRules Rules() => new(ParameterVersion.Trim(), MinDurationSeconds, MaxDurationSeconds,
        MinFrequencyPercent / 100, MaxFrequencyPercent / 100, MinAreaPercent / 100, MaxAreaPercent / 100, EventGapSeconds);
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ParameterVersion)) throw new ArgumentException("二次判定参数版本不能为空。");
        Rules().Validate();
        if (MaxDurationSeconds > 3 || EventGapSeconds > 3)
            throw new ArgumentException("目标检测时间跨度和事件合并间隔不能超过3秒采集窗口。");
    }
}
