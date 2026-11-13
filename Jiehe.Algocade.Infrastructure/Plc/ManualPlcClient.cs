using Jiehe.Algocade.Core.Interfaces;
using Jiehe.Algocade.Core.Models;

namespace Jiehe.Algocade.Infrastructure.Plc;

/// <summary>Explicit manual commissioning events only. Never pretends to be a connected PLC.</summary>
public sealed class ManualPlcClient : IPlcClient
{
    private readonly string source = "manual-" + Guid.NewGuid().ToString("N");
    private ulong sequence;
    private readonly SemaphoreSlim send = new(1);
    public bool IsConnected => false;
    public string Status => "未接入 · 手动联调";
    public event Func<PlcEvent, CancellationToken, Task>? EventReceived;
    public Task ConnectAsync(CancellationToken ct) => Task.CompletedTask;
    public Task DisconnectAsync() => Task.CompletedTask;
    public Task AcknowledgeAsync(PlcEvent value, CancellationToken ct) => Task.FromException(new NotSupportedException("PLC 尚未接入，不能确认真实设备请求。"));
    public Task PublishResultAsync(InspectionRecord result, CancellationToken ct) => Task.FromException(new NotSupportedException("PLC 尚未接入，不能写入硬件判定。"));
    public async Task PublishAsync(StationId station, PlcEventKind kind, string cycleKey, CancellationToken ct = default)
    {
        await send.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var value = new PlcEvent(source, ++sequence, station, kind, cycleKey);
            if (EventReceived is { } handler)
                foreach (Func<PlcEvent, CancellationToken, Task> receiver in handler.GetInvocationList()) await receiver(value, ct).ConfigureAwait(false);
        }
        finally { send.Release(); }
    }
}
