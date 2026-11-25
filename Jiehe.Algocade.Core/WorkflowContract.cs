namespace Jiehe.Algocade.Core;

public enum MotorDirection { Forward, Reverse }
public sealed record CaptureResult(MotorDirection Direction, string RunId, string ScopeId,
    bool Passed, string OriginalImage, string OverlayImage, string Directory, long Samples, double SampleRate)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public double[] CalibratedSamples { get; init; } = [];
    public string Unit { get; init; } = "";
    public string DataFile { get; init; } = "";
    public Models.DetectionReview? Detection { get; init; }
    public string DetectionJson { get; init; } = "";
}
public sealed record CycleResult(CaptureResult Forward, CaptureResult Reverse)
{
    public bool Passed => Forward.Passed && Reverse.Passed;
}

public interface ICaptureSession
{
    Task<CaptureResult> CaptureAsync(string serialNumber, MotorDirection direction, string archiveRoot, CancellationToken cancellationToken);
}

public sealed class CycleRunner(ICaptureSession session, Func<TimeSpan, CancellationToken, Task>? delay = null)
{
    private int busy;
    public event Action<string>? Progress;
    public event Action<CaptureResult>? DirectionCompleted;
    public async Task<CycleResult> RunAsync(string sn, TimeSpan interval, string root, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sn);
        if (sn.Length > 128) throw new ArgumentException("编号不能超过 128 个字符。");
        if (interval < TimeSpan.Zero || interval > TimeSpan.FromMinutes(10)) throw new ArgumentOutOfRangeException(nameof(interval));
        if (Interlocked.CompareExchange(ref busy, 1, 0) != 0) throw new InvalidOperationException("已有一组检测正在执行。");
        try
        {
            Progress?.Invoke("正转：采集 3 秒并等待图片推理");
            var forward = await session.CaptureAsync(sn, MotorDirection.Forward, root, ct);
            DirectionCompleted?.Invoke(forward);
            Progress?.Invoke($"等待切换反转：{interval.TotalSeconds:0.#} 秒（电机由外部设备控制）");
            await (delay ?? Task.Delay)(interval, ct);
            ct.ThrowIfCancellationRequested();
            Progress?.Invoke("反转：采集 3 秒并等待图片推理");
            var reverse = await session.CaptureAsync(sn, MotorDirection.Reverse, root, ct);
            if (reverse.RunId != forward.RunId || reverse.ScopeId == forward.ScopeId)
                throw new InvalidDataException("两方向必须属于同一运行的不同采集 Scope。");
            DirectionCompleted?.Invoke(reverse);
            return new CycleResult(forward, reverse);
        }
        finally { Volatile.Write(ref busy, 0); }
    }
}
