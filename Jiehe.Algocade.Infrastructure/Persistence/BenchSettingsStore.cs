using System.Text.Json;
using Jiehe.Algocade.Core.Motion;
using Jiehe.Algocade.Core.Models;

namespace Jiehe.Algocade.Infrastructure.Persistence;

public sealed record BenchSettings
{
    public string StorageRoot { get; init; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "JieheMotor", "AlgocadeMotionBench", "results");
    public int Station { get; init; }
    public int RepeatCount { get; init; } = 1;
    public int AutoRounds { get; init; }
    public double IntervalSeconds { get; init; } = .2;
    public double LateThresholdMs { get; init; } = 100;
    public double Volume { get; init; } = .3;
    public double ListeningGain { get; init; }=100;
    public double StabilityTimeoutSeconds {get;init;}=10;
    public double ForwardWaitSeconds {get;init;}
    public double ReverseWaitSeconds {get;init;}=2;
    public string TestLabel { get; init; } = "采集听音验证";
    public CaptureLabels Labels { get; init; }=new();
    public CaptureLabelHistory? LabelHistory { get; init; }
    public MotionSettings Motion { get; init; }=new();
    public SvmSettings Svm { get; init; } = new();
    public DetectionSettings Detection { get; init; } = new();
    public void Validate()
    {
        if (Detection is null) throw new ArgumentException("目标检测二次判定参数不能为空。"); Detection.Validate();
        if (Svm is null) throw new ArgumentException("综合指标分类参数不能为空。"); Svm.Validate();
        if(Labels is null)throw new ArgumentException("采集标签不能为空。");Labels.Validate();LabelHistory?.Validate();
        if(Motion is null)throw new ArgumentException("运动参数不能为空。");Motion.Validate();
        if (!Path.IsPathFullyQualified(StorageRoot)) throw new ArgumentException("保存目录必须为绝对路径。");
        if (Station is < 0 or > 1 || RepeatCount is < 1 or > 10000) throw new ArgumentException("工位或重复次数无效。");
        if(AutoRounds is <0 or >10000)throw new ArgumentException("循环轮数须为0–10000，0表示持续循环。");
        if (!double.IsFinite(IntervalSeconds) || IntervalSeconds is < 0 or > 600) throw new ArgumentException("工位切换等待须为0–600秒。");
        if (!double.IsFinite(LateThresholdMs) || LateThresholdMs is < 20 or > 2000) throw new ArgumentException("迟延统计阈值须为20–2000ms。");
        if (!double.IsFinite(Volume) || Volume is < 0 or > 1) throw new ArgumentException("音量须为0–100%。");
        if(!double.IsFinite(ListeningGain)||ListeningGain is <1 or >1000)throw new ArgumentException("听音增益须为1–1000倍。");
        if(!double.IsFinite(StabilityTimeoutSeconds)||StabilityTimeoutSeconds is <.3 or >120)throw new ArgumentException("判稳超时须为0.3–120秒。");
        if(!double.IsFinite(ForwardWaitSeconds)||ForwardWaitSeconds is <0 or >600)throw new ArgumentException("正转采集前等待须为0–600秒。");
        if(!double.IsFinite(ReverseWaitSeconds)||ReverseWaitSeconds is <0 or >600)throw new ArgumentException("反转采集前等待须为0–600秒。");
        if (string.IsNullOrWhiteSpace(TestLabel) || TestLabel.Length > 60) throw new ArgumentException("试验名称须为1–60字。");
    }
}
public sealed class BenchSettingsStore(string path)
{
    public static string DefaultPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "JieheMotor", "AlgocadeMotionBench", "settings.json");
    public BenchSettings Load()
    {
        if (!File.Exists(path)) return new();
        var value = JsonSerializer.Deserialize<BenchSettings>(File.ReadAllBytes(path)) ?? throw new InvalidDataException("参数文件为空。");
        value.Validate();
        // Current laboratory workflow does not wait for a remove/reinsert edge, including old saved settings.
        return value with { Motion=value.Motion with {RepeatSameMotor=true} };
    }
    public void Save(BenchSettings value)
    {
        value.Validate(); Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        string pending = path + ".tmp";
        File.WriteAllBytes(pending, JsonSerializer.SerializeToUtf8Bytes(value, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(pending, path, true);
    }
}
