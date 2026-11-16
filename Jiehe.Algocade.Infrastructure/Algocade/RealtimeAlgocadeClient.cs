using Algocade.Workflow.Protocol;
using Jiehe.Algocade.Core;
using Jiehe.Algocade.Core.Interfaces;
using Jiehe.Algocade.Core.Models;

namespace Jiehe.Algocade.Infrastructure.Algocade;

public sealed class RealtimeAlgocadeClient(Func<IRuntimeTransport> factory) : IAcquisitionClient
{
    private WorkflowSession? session;
    private Task? observation;
    private bool disconnecting;
    public bool IsReady => session?.IsReady == true;
    public string RunId => session?.RunId ?? "";
    public string CommittedArchivePath { get; private set; } = "";
    public event Action<SignalFrame>? Continuous;
    public event Action<CaptureFrame>? Captured;
    public event Action<string>? Message;
    public event Action<string>? Disconnected;
    public async Task ConnectAsync(CancellationToken ct = default)
    {
        if (session is not null) throw new InvalidOperationException("请先断开现有会话。");
        var value = new WorkflowSession(factory(), Dispatch);
        disconnecting = false;
        value.Message += Log;
        session = value;
        try { await value.StartAsync().WaitAsync(ct).ConfigureAwait(false); observation = ObserveAsync(value); }
        catch { try { await value.CloseAsync().ConfigureAwait(false); } finally { value.Message -= Log; session = null; } throw; }
    }
    private async Task ObserveAsync(WorkflowSession value)
    {
        try { await value.Completion.ConfigureAwait(false); if (!disconnecting) Disconnected?.Invoke("Algocade 运行已结束。"); }
        catch (Exception ex) { Disconnected?.Invoke(ex.Message); Log("采集会话异常：" + ex); }
    }
    private void Log(string message) => Message?.Invoke(message);
    public Task TriggerAsync(CancellationToken ct = default) => session?.TriggerWindowAsync(ct) ?? throw new InvalidOperationException("尚未连接。");
    public async Task DisconnectAsync()
    {
        var value = session;
        if (value is null) return;
        disconnecting = true;
        try { await value.CloseAsync().ConfigureAwait(false); }
        finally
        {
            CommittedArchivePath = value.CommittedArchivePath;
            if (observation is not null) await observation.ConfigureAwait(false);
            value.Message -= Log; session = null;
        }
    }
    private void Dispatch(DataUpdate update)
    {
        var station = WorkflowContract.Station(update.EndpointId);
        SignalFrame? signal = null;
        if (update.Signal is { } source)
        {
            var unit = source.Measurement?.Unit ?? update.DataDescriptor?.Value?.Measurement?.Unit ?? update.DataDescriptor?.Value?.Unit ?? "";
            signal = new SignalFrame(station, update.RunId, update.Scope?.Id ?? "", update.GenerationId,
                source.StartSampleIndex, source.SampleRateHz, source.Samples.ToArray(), update.Mode == UpdateMode.Replace,
                update.Scope?.Starts == true, update.Scope?.Ends == true, unit);
        }
        if (update.EndpointId is WorkflowContract.ContinuousA or WorkflowContract.ContinuousB)
        {
            if (signal is not null) Continuous?.Invoke(signal);
            return;
        }
        if (update.Scope is not { Kind: "capture" } scope || string.IsNullOrWhiteSpace(scope.Id))
            throw new InvalidDataException("正式采集输出缺少 capture Scope，拒绝猜测产品归属。");
        var part = update.EndpointId switch
        {
            WorkflowContract.Signal or WorkflowContract.SignalB => CapturePart.Signal,
            WorkflowContract.Original or WorkflowContract.OriginalB => CapturePart.OriginalImage,
            WorkflowContract.Overlay or WorkflowContract.OverlayB => CapturePart.OverlayImage,
            _ => CapturePart.Prediction
        };
        ImageFrame? image = null;
        if (update.Image is { } pixels)
        {
            if (pixels.Width <= 0 || pixels.Height <= 0 || pixels.Width > 16384 || pixels.Height > 16384 || pixels.Stride < pixels.Width * 4L
                || pixels.Pixels.Length != pixels.Stride * (long)pixels.Height || pixels.PixelFormat is not ("Rgba32" or "Bgra32"))
                throw new InvalidDataException("推理图像格式无效。");
            image = new ImageFrame(pixels.Width, pixels.Height, pixels.Stride, pixels.PixelFormat, pixels.Pixels.ToByteArray());
        }
        bool? passed = update.Scalar?.ValueCase == Scalar.ValueOneofCase.Boolean ? update.Scalar.Boolean : null;
        Captured?.Invoke(new CaptureFrame(station, update.RunId, scope.Id, part, scope.Starts, scope.Ends, signal, image, passed,
            update.Scalar is not null, update.GenerationId));
    }
    public ValueTask DisposeAsync() => new(DisconnectAsync());
}
