using Jiehe.Algocade.Core;
using System.Runtime.CompilerServices;
using Algocade.Workflow.Protocol;
using Grpc.Core;
using Grpc.Net.Client;

namespace Jiehe.Algocade.Infrastructure.Algocade;

public interface IRuntimeTransport : IAsyncDisposable
{
    IReadOnlyList<string> ObservationIds => WorkflowContract.Endpoints;
    Task ConnectAsync(CancellationToken ct);
    Task<RunStatus> PrepareAsync(CancellationToken ct);
    Task<RunStatus> StartAsync(string runId);
    Task<RunStatus> StatusAsync(string runId);
    Task<RunStatus> StopAsync(string runId);
    Task ReleaseAsync(string runId);
    Task<ulong> TriggerAsync(string runId, string triggerId, ulong sequence);
    IAsyncEnumerable<DataEvent> ObserveAsync(string runId, string endpoint, CancellationToken ct);
}

public interface IRuntimeMessages { event Action<string>? Message; }
public sealed class GrpcRuntimeTransport(string projectDirectory, string? archiveRoot = null, bool production = false, WorkflowProfile? profile = null) : IRuntimeTransport, IRuntimeMessages
{
    public event Action<string>? Message;
    public IReadOnlyList<string> ObservationIds => profile?.ObservationIds ?? (production ? WorkflowContract.ProductionEndpoints : WorkflowContract.Endpoints);
    private readonly RuntimeProcess owner = new();
    private GrpcChannel? channel;
    private WorkflowRuntime.WorkflowRuntimeClient client = null!;
    private Metadata headers = null!;
    public async Task ConnectAsync(CancellationToken ct)
    {
        owner.Message += ForwardMessage;
        await owner.StartAsync(projectDirectory, ct, archiveRoot: archiveRoot, profile: profile);
        channel = GrpcChannel.ForAddress(owner.Address!, new GrpcChannelOptions { MaxReceiveMessageSize = 32 * 1024 * 1024 });
        client = new(channel);
        headers = new Metadata { { "authorization", "Bearer " + owner.Token } };
    }
    private void ForwardMessage(string line) => Message?.Invoke(line);
    public async Task<RunStatus> PrepareAsync(CancellationToken ct)
    {
        var request = new PrepareRequest { ContractHash = profile?.Hash ?? WorkflowContract.Hash };
        request.ObservationIds.Add(ObservationIds);
        if (archiveRoot is not null) { request.ArchiveDirectory = "."; request.ArchiveRunName = "Run_" + DateTime.Now.ToString("yyyyMMdd_HHmmss_fff") + "_" + Guid.NewGuid().ToString("N")[..8]; }
        return await client.PrepareRunAsync(request, headers, DateTime.UtcNow.AddSeconds(30), ct);
    }
    public async Task<RunStatus> StartAsync(string id) => await client.StartAsync(new RunRequest { RunId = id }, headers, DateTime.UtcNow.AddSeconds(10));
    public async Task<RunStatus> StatusAsync(string id) => await client.GetStatusAsync(new RunRequest { RunId = id }, headers, DateTime.UtcNow.AddSeconds(5));
    public async Task<RunStatus> StopAsync(string id) => await client.StopAsync(new RunRequest { RunId = id }, headers, DateTime.UtcNow.AddSeconds(5));
    public async Task ReleaseAsync(string id) => await client.ReleaseRunAsync(new RunRequest { RunId = id }, headers, DateTime.UtcNow.AddSeconds(5));
    public async Task<ulong> TriggerAsync(string runId, string triggerId, ulong sequence) =>
        (await client.FireTriggerAsync(new TriggerRequest { RunId = runId, TriggerId = triggerId, Sequence = sequence }, headers, DateTime.UtcNow.AddSeconds(5))).Sequence;
    public async IAsyncEnumerable<DataEvent> ObserveAsync(string id, string endpoint, [EnumeratorCancellation] CancellationToken ct)
    {
        var request = new ObserveRequest { RunId = id };
        using var stream = endpoint switch
        {
            WorkflowContract.Signal => client.Observe_Recording_ecebf536a5944db6a1577d9d07fe8b9f(request, headers, cancellationToken: ct),
            WorkflowContract.SignalB => client.Observe_Recording_2f0201ecbde54d6daa3b4deb1a90baa9(request, headers, cancellationToken: ct),
            WorkflowContract.ContinuousA => client.Observe_Recording_cd409bd12c5e4b0bba97dc1bf7263e98(request, headers, cancellationToken: ct),
            WorkflowContract.ContinuousB => client.Observe_Recording_d87a68ad8fc8407d93ac795aa5910878(request, headers, cancellationToken: ct),
            WorkflowContract.Original => client.Observe_Recording_8f52b925790446c6b99cda621afd048c(request, headers, cancellationToken: ct),
            WorkflowContract.Overlay => client.Observe_Recording_2db00035b83e433fb6a639a4783a1f5d(request, headers, cancellationToken: ct),
            WorkflowContract.Passed => client.Observe_Recording_a04accef7b87493cb5d6cbc306b9a539(request, headers, cancellationToken: ct),
            WorkflowContract.OriginalB => client.Observe_Recording_8c9d87e46cdc41dbadb32af830a1859f(request, headers, cancellationToken: ct),
            WorkflowContract.OverlayB => client.Observe_Recording_43518466e523478a966838902a6d7687(request, headers, cancellationToken: ct),
            WorkflowContract.PassedB => client.Observe_Recording_ba277b09c01c458f88fc2c0bc29ae7d4(request, headers, cancellationToken: ct),
            _ => throw new ArgumentException("未知订阅端点。", nameof(endpoint))
        };
        while (await stream.ResponseStream.MoveNext(ct)) yield return stream.ResponseStream.Current;
    }
    public async ValueTask DisposeAsync()
    {
        try { await owner.DisposeAsync(); }
        finally { owner.Message -= ForwardMessage; channel?.Dispose(); }
    }
}
