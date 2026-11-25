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
public sealed class GrpcRuntimeTransport(string projectDirectory, string? archiveRoot = null, bool production = false, WorkflowProfile? profile = null,
    IReadOnlyDictionary<string,string>? observationMethods = null) : IRuntimeTransport, IRuntimeMessages
{
    public event Action<string>? Message;
    public IReadOnlyList<string> ObservationIds => observationMethods?.Keys.ToArray() ?? profile?.ObservationIds ?? (production ? WorkflowContract.ProductionEndpoints : WorkflowContract.Endpoints);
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
        using var stream = observationMethods is not null && observationMethods.TryGetValue(endpoint, out var exportedMethod)
            ? ObserveMethod(request, exportedMethod, ct) : profile?.BoxOutput is { } boxes && endpoint == boxes.EndpointId
            ? ObserveBoxes(request, boxes, ct) : endpoint switch
        {
            WorkflowContract.Signal => client.Observe_Recording_ecebf536a5944db6a1577d9d07fe8b9f(request, headers, cancellationToken: ct),
            WorkflowContract.ContinuousB => client.Observe_Recording_d87a68ad8fc8407d93ac795aa5910878(request, headers, cancellationToken: ct),
            WorkflowContract.Original => client.Observe_Recording_8f52b925790446c6b99cda621afd048c(request, headers, cancellationToken: ct),
            _ when ObservationIds.Contains(endpoint) => ObserveMethod(request,
                "/algocade.workflow.v1.WorkflowRuntime/Observe_Recording_" + endpoint.Replace("-", ""), ct),
            _ => throw new ArgumentException("未知订阅端点。", nameof(endpoint))
        };
        while (await stream.ResponseStream.MoveNext(ct)) yield return stream.ResponseStream.Current;
    }
    private AsyncServerStreamingCall<DataEvent> ObserveBoxes(ObserveRequest request, DetectionBoxContract boxes, CancellationToken ct)
    {
        boxes.Validate();
        return ObserveMethod(request, boxes.ObserveMethod, ct);
    }
    private AsyncServerStreamingCall<DataEvent> ObserveMethod(ObserveRequest request, string path, CancellationToken ct)
    {
        if (!path.StartsWith("/algocade.workflow.v1.WorkflowRuntime/Observe_", StringComparison.Ordinal) || path.Count(c=>c=='/') != 2 || path.Any(char.IsWhiteSpace))
            throw new InvalidDataException("导出契约中的订阅RPC路径无效。");
        int separator = path.LastIndexOf('/');
        var method = new Method<ObserveRequest, DataEvent>(MethodType.ServerStreaming,
            path[1..separator], path[(separator + 1)..],
            Marshallers.Create<ObserveRequest>(x => Google.Protobuf.MessageExtensions.ToByteArray(x), ObserveRequest.Parser.ParseFrom),
            Marshallers.Create<DataEvent>(x => Google.Protobuf.MessageExtensions.ToByteArray(x), DataEvent.Parser.ParseFrom));
        return channel!.CreateCallInvoker().AsyncServerStreamingCall(method, null, new CallOptions(headers, cancellationToken: ct), request);
    }
    public async ValueTask DisposeAsync()
    {
        try { await owner.DisposeAsync(); }
        finally { owner.Message -= ForwardMessage; channel?.Dispose(); }
    }
}
