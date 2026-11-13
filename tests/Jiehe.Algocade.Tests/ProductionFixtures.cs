using System.Collections.Concurrent;
using Jiehe.Algocade.Core;
using Jiehe.Algocade.Core.Interfaces;
using Jiehe.Algocade.Core.Models;

namespace Jiehe.Algocade.Tests;

internal sealed class MemoryAcquisition : IAcquisitionClient
{
    public bool IsReady { get; private set; }
    public string RunId => "production-run";
    public event Action<SignalFrame>? Continuous;
    public event Action<CaptureFrame>? Captured;
    public event Action<string>? Message;
    public bool AutoSamples = true;
    public bool LoseReply;
    public int Triggers, Disconnects;
    public Task ConnectAsync(CancellationToken ct = default) { IsReady = true; Message?.Invoke("fake connected"); return Task.CompletedTask; }
    public Task TriggerAsync(CancellationToken ct = default)
    {
        Triggers++;
        if (AutoSamples) { EmitSamples(StationId.A, "scope-" + Triggers); EmitSamples(StationId.B, "scope-" + Triggers); }
        if (LoseReply) throw new IOException("lost trigger reply");
        return Task.CompletedTask;
    }
    public void Emit(CaptureFrame frame) => Captured?.Invoke(frame);
    public void EmitContinuous(StationId station, double value = .01, long start = 0)
        => Continuous?.Invoke(new(station, RunId, "", "continuous", start, 51200, Enumerable.Repeat(value, 1024).ToArray(), false, false, false, "g"));
    public void EmitSamples(StationId station, string scope, double[]? values = null, double rate = 2)
    {
        var signal = new SignalFrame(station, RunId, scope, "signal-" + scope, 0, rate, values ?? [1, -1, 2, -2, 1, -1], true, true, true, "g");
        Emit(new(station, RunId, scope, CapturePart.Signal, true, true, Signal: signal));
    }
    public void EmitImages(StationId station, string scope, bool? passed = true, ImageFrame? image = null)
    {
        image ??= new(2, 2, 8, "Rgba32", [255,0,0,255, 0,255,0,255, 0,0,255,255, 255,255,255,255]);
        Emit(new(station, RunId, scope, CapturePart.OriginalImage, true, true, Image: image));
        Emit(new(station, RunId, scope, CapturePart.OverlayImage, true, true, Image: image));
        Emit(new(station, RunId, scope, CapturePart.Prediction, true, true, Passed: passed, PredictionPresent: true));
    }
    public Task DisconnectAsync() { IsReady = false; Disconnects++; return Task.CompletedTask; }
    public ValueTask DisposeAsync() => new(DisconnectAsync());
}
internal sealed class MemoryAudio : IAudioMonitor
{
    public StationId? SelectedStation { get; private set; }
    public string? Error => null;
    public double Volume { get; set; }
    public double Gain { get; set; }=1;
    public List<StationId?> Selections { get; } = [];
    public List<SignalFrame> Heard { get; } = [];
    public void Select(StationId? station) { SelectedStation = station; Selections.Add(station); }
    public void Push(SignalFrame frame) { if (frame.Station == SelectedStation) Heard.Add(frame); }
    public ValueTask DisposeAsync() { Select(null); return ValueTask.CompletedTask; }
}
internal sealed class MemorySvm : ISvmInference
{
    public Func<CancellationToken, Task<SvmResult>>? Hook;
    public int Calls;
    public ConcurrentQueue<(double[] Forward,double[] Reverse,double Rate)> Inputs {get;}=new();
    public Task<SvmResult> InferAsync(double[] forward, double[] reverse, double rate, CancellationToken ct)
    { Inputs.Enqueue((forward,reverse,rate));Interlocked.Increment(ref Calls); return Hook?.Invoke(ct) ?? Task.FromResult(new SvmResult(true, -.5)); }
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
internal sealed class MemoryRepository : IInspectionRepository
{
    public bool Accept = true;
    public ConcurrentDictionary<string, InspectionRecord> Records { get; } = new();
    public bool Enqueue(InspectionRecord record) { Records[record.Id] = record; return Accept; }
    public Task<IReadOnlyList<InspectionRecord>> ReadAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<InspectionRecord>>(Records.Values.ToArray());
}
