using Jiehe.Algocade.Core.Models;

namespace Jiehe.Algocade.Core.Interfaces;

public interface IAcquisitionClient : IAsyncDisposable
{
    bool IsReady { get; }
    string RunId { get; }
    event Action<SignalFrame>? Continuous;
    event Action<CaptureFrame>? Captured;
    event Action<string>? Message;
    Task ConnectAsync(CancellationToken ct = default);
    Task TriggerAsync(CancellationToken ct = default);
    Task DisconnectAsync();
}
public interface IAudioMonitor : IAsyncDisposable
{
    StationId? SelectedStation { get; }
    string? Error { get; }
    double Volume { get; set; }
    double Gain { get; set; }
    void Select(StationId? station);
    void Push(SignalFrame frame);
}
public interface ISvmInference : IAsyncDisposable
{
    Task<SvmResult> InferAsync(double[] forward, double[] reverse, double sampleRate, CancellationToken ct);
    Task<SvmResult> InferAsync(double[] forward, double[] reverse, double sampleRate, string modelPath, CancellationToken ct)
        => string.IsNullOrEmpty(modelPath) ? InferAsync(forward, reverse, sampleRate, ct)
            : throw new NotSupportedException("当前综合指标分类推理器不支持指定模型文件。");
}
public interface IInspectionRepository
{
    bool Enqueue(InspectionRecord record);
    Task<IReadOnlyList<InspectionRecord>> ReadAsync(CancellationToken ct = default);
}
public interface IPlcClient
{
    bool IsConnected { get; }
    string Status { get; }
    event Func<PlcEvent, CancellationToken, Task>? EventReceived;
    Task ConnectAsync(CancellationToken ct);
    Task DisconnectAsync();
    // Receipt acknowledgment is independent from inference completion. Point mapping is supplied later.
    Task AcknowledgeAsync(PlcEvent value, CancellationToken ct);
    Task PublishResultAsync(InspectionRecord result, CancellationToken ct);
}
