using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Algocade.Workflow.Protocol;
using Google.Protobuf;
using Jiehe.Algocade.Core;

namespace Jiehe.Algocade.Tests;

internal sealed class Scratch : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "jiehe-tests", Guid.NewGuid().ToString("N"));
    public Scratch() => Directory.CreateDirectory(Path);
    public void Dispose() => Directory.Delete(Path, recursive: true);
}
internal static class Frames
{
    public static DataUpdate Frame(string endpoint, string scope = "scope-1", long sequence = 1, bool passed = true)
    {
        var frame = new DataUpdate
        {
            RunId = "run-1", EndpointId = endpoint, Sequence = sequence, GenerationId = scope + endpoint,
            Scope = new Scope { Id = scope, Kind = "capture", Starts = true, Ends = true }, Mode = UpdateMode.Replace
        };
        switch (endpoint)
        {
            case WorkflowContract.Signal:
            case WorkflowContract.SignalB:
                frame.DataDescriptor = new DataDescriptor { Shape = "signal" };
                frame.Signal = new SignalBatch { SampleRateHz = 2, StartTimeSeconds = 1.5, StartSampleIndex = 3, Measurement = new Measurement { Unit = "g" } };
                frame.Signal.Samples.Add([1.0, -2.0, 3.0, -4.0, 5.0, -6.0]);
                break;
            case WorkflowContract.Passed:
            case WorkflowContract.PassedB:
                frame.DataDescriptor = new DataDescriptor { Shape = "scalar" }; frame.Scalar = new Scalar { Boolean = passed }; break;
            default:
                frame.DataDescriptor = new DataDescriptor { Shape = "image" };
                frame.Image = new Image { Width = 2, Height = 2, Stride = 12, PixelFormat = "Rgba32",
                    Pixels = ByteString.CopyFrom([255,0,0,255, 0,255,0,255, 99,99,99,99, 0,0,255,255, 255,255,255,255, 88,88,88,88]) };
                break;
        }
        return frame;
    }
}

internal sealed class FakeRuntime : IRuntimeTransport
{
    public readonly ConcurrentQueue<string> Calls = new();
    public readonly ConcurrentQueue<ulong> Sequences = new();
    public Func<CancellationToken, Task>? ConnectHook, PrepareHook;
    public Func<Task>? StartHook;
    public bool LoseTriggerReply, OmitImages, OmitSignal, FailOnStop, FailStream, OmitReady, LoseStartReply;
    public int Disposals, Triggers;
    public bool Production;
    public bool TriggerNotReady;
    public WorkflowProfile? Profile;
    public bool AutoContinuous;
    public bool ThreeSecondSvmSignal;
    public bool? FixedPrediction;
    public Func<string, string, DataUpdate>? CaptureFrameFactory;
    public double AutoContinuousValue=.001;
    public double AutoContinuousSlope;
    private readonly CancellationTokenSource continuousStop=new();
    private Task? continuous;
    public IReadOnlyList<string> ObservationIds => Profile?.ObservationIds ?? (Production ? WorkflowContract.ProductionEndpoints : WorkflowContract.Endpoints);
    public void Publish(DataUpdate value) => streams[value.EndpointId].Writer.TryWrite(new DataEvent { Update = value });
    private RunState state = RunState.Prepared;
    private readonly Dictionary<string, Channel<DataEvent>> streams = WorkflowContract.ProductionEndpoints.ToDictionary(x => x, _ => Channel.CreateUnbounded<DataEvent>());
    public async Task ConnectAsync(CancellationToken ct) { Calls.Enqueue("connect"); if (ConnectHook is not null) await ConnectHook(ct); }
    public async Task<RunStatus> PrepareAsync(CancellationToken ct) { Calls.Enqueue("prepare"); foreach(var endpoint in ObservationIds) if(!streams.ContainsKey(endpoint))streams.Add(endpoint,Channel.CreateUnbounded<DataEvent>()); if (PrepareHook is not null) await PrepareHook(ct); return Status(); }
    public async Task<RunStatus> StartAsync(string runId)
    {
        Calls.Enqueue("start"); if (StartHook is not null) await StartHook(); state = RunState.Running;
        if (LoseStartReply) throw new TimeoutException("Start reply lost");
        if(AutoContinuous&&Profile is not null)continuous=Task.Run(PublishContinuousAsync);
        return Status();
    }
    private async Task PublishContinuousAsync()
    {
        long sequence=0,index=0;var ct=continuousStop.Token;
        try
        {
            while(!ct.IsCancellationRequested)
            {
                var frame=new DataUpdate{RunId="run-1",EndpointId=Profile!.Continuous,Sequence=++sequence,GenerationId="auto-live",Mode=UpdateMode.Append,AppendKind=AppendKind.Samples,
                    Scope=new Scope{Kind="run",Id="auto-live",Starts=sequence==1},Signal=new SignalBatch{SampleRateHz=1000,StartSampleIndex=index,Measurement=new Measurement{Unit="g"}}};
                double value=Volatile.Read(ref AutoContinuousValue),slope=Volatile.Read(ref AutoContinuousSlope);
                frame.Signal.Samples.Add(Enumerable.Range(0,20).Select(i=>value+slope*(index+i)/1000));Publish(frame);index+=20;
                await Task.Delay(20,ct);
            }
        }
        catch(OperationCanceledException)when(ct.IsCancellationRequested){}
    }
    private RunStatus Status()
    {
        var result = new RunStatus { RunId = "run-1", State = state };
        if (state == RunState.Running && !TriggerNotReady) result.ReadyTriggerIds.Add([WorkflowContract.StartTrigger, WorkflowContract.EndTrigger]);
        if (state == RunState.Failed) result.Errors.Add("SDK Disconnect failed");
        return result;
    }
    public Task<RunStatus> StatusAsync(string runId) => Task.FromResult(Status());
    public async Task<RunStatus> StopAsync(string runId)
    {
        continuousStop.Cancel();if(continuous is not null)await continuous;
        Calls.Enqueue("stop"); state = FailOnStop ? RunState.Failed : RunState.Stopped;
        foreach (var stream in streams.Values)
        {
            stream.Writer.TryWrite(new DataEvent { Completed = Status() }); stream.Writer.TryComplete();
        }
        return Status();
    }
    public Task ReleaseAsync(string runId) { Calls.Enqueue("release"); return Task.CompletedTask; }
    public Task<ulong> TriggerAsync(string runId, string triggerId, ulong sequence)
    {
        Calls.Enqueue(triggerId == WorkflowContract.StartTrigger ? "trigger" : "end-trigger"); Sequences.Enqueue(sequence);
        if (triggerId == WorkflowContract.EndTrigger) return Task.FromResult(sequence);
        var capture = Interlocked.Increment(ref Triggers);
        if (FailStream) { streams[WorkflowContract.Overlay].Writer.TryComplete(new IOException("fake stream failure")); return Task.FromResult(sequence); }
        foreach (var endpoint in ObservationIds.Where(x => x is not (WorkflowContract.ContinuousA or WorkflowContract.ContinuousB)).Reverse())
        {
            if (OmitImages && endpoint == (Profile?.Overlay ?? WorkflowContract.Overlay)) continue;
            if (OmitSignal && endpoint == (Profile?.Signal ?? WorkflowContract.Signal)) continue;
            var frame=CaptureFrameFactory?.Invoke(endpoint,$"scope-{capture}") ?? Frames.Frame(endpoint,$"scope-{capture}",capture,passed:FixedPrediction??capture%2==1);
            frame.Sequence=capture;
            if(ThreeSecondSvmSignal&&frame.Signal is not null)
            {
                frame.Signal.SampleRateHz=1000;frame.Signal.StartSampleIndex=0;frame.Signal.Samples.Clear();
                frame.Signal.Samples.Add(Enumerable.Repeat((Profile?.Station==Jiehe.Algocade.Core.Models.StationId.B?.02:.01)*capture,3000));
            }
            streams[endpoint].Writer.TryWrite(new DataEvent { Update=frame });
        }
        if (LoseTriggerReply) throw new TimeoutException("Trigger reply lost");
        return Task.FromResult(sequence);
    }
    public async IAsyncEnumerable<DataEvent> ObserveAsync(string runId, string endpoint, [EnumeratorCancellation] CancellationToken ct)
    {
        Calls.Enqueue("subscribe:" + endpoint);
        if (!OmitReady) yield return new DataEvent { Ready = new SubscriptionReady() };
        await foreach (var item in streams[endpoint].Reader.ReadAllAsync(ct)) yield return item;
    }
    public async ValueTask DisposeAsync()
    {
        continuousStop.Cancel();if(continuous is not null)await continuous;
        Calls.Enqueue("dispose"); Interlocked.Increment(ref Disposals);
        foreach (var stream in streams.Values) stream.Writer.TryComplete();
    }
}
