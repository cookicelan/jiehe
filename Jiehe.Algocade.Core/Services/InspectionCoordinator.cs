using System.Threading.Channels;
using Jiehe.Algocade.Core.Interfaces;
using Jiehe.Algocade.Core.Models;

namespace Jiehe.Algocade.Core.Services;

/// <summary>Fast in-memory capture routing. Disk, Python and UI rendering never run on this path.</summary>
public sealed class InspectionCoordinator : IAsyncDisposable
{
    private readonly IAcquisitionClient acquisition;
    private readonly IAudioMonitor audio;
    private readonly ISvmInference svm;
    private readonly IInspectionRepository repository;
    private readonly object gate = new();
    private readonly SemaphoreSlim controls = new(1);
    private readonly Dictionary<StationId, MotorCycle> current = [];
    private readonly Dictionary<(string Run, string Scope), (MotorCycle Cycle, DirectionState Direction)> scopes = [];
    private readonly Dictionary<string, (ulong Sequence, PlcEvent Event)> plcSequences = [];
    private readonly HashSet<(string Run, string Scope)> retiredScopes = [];
    private readonly Queue<(string Run, string Scope)> retiredOrder = [];
    private string? invalidRun;
    private readonly Channel<MotorCycle> analysis = Channel.CreateBounded<MotorCycle>(16);
    private readonly CancellationTokenSource lifetime = new();
    private readonly Task analyzer;
    private readonly HashSet<Task> watchers = [];
    private readonly Func<DateTimeOffset> clock;
    private readonly Func<StationId, string> stability;
    private (MotorCycle Cycle, DirectionState Direction)? window;
    private readonly Dictionary<StationId, (DateTimeOffset Time, SignalFrame Frame)> latest = [];
    private bool disposed;
    public event Action<string>? Message;
    public InspectionCoordinator(IAcquisitionClient acquisition, IAudioMonitor audio, ISvmInference svm,
        IInspectionRepository repository, Func<DateTimeOffset>? clock = null, Func<StationId, string>? stability = null)
    {
        this.acquisition = acquisition; this.audio = audio; this.svm = svm; this.repository = repository;
        this.clock = clock ?? (() => DateTimeOffset.Now);
        this.stability = stability ?? (_ => "数据不足");
        acquisition.Continuous += OnContinuous; acquisition.Captured += OnCaptured;
        analyzer = Task.Run(AnalyzeAsync);
    }
    public MotorCycle? GetCurrent(StationId station) { lock (gate) return current.GetValueOrDefault(station); }
    public (DateTimeOffset Time, SignalFrame Frame)? Latest(StationId station) { lock (gate) return latest.TryGetValue(station, out var value) ? value : null; }
    public bool IsCapturing { get { lock (gate) return window is not null; } }
    public (double[] Samples, double Seconds) Preview(StationId station)
    {
        lock (gate)
        {
            if (!current.TryGetValue(station, out var cycle)) return ([], 0);
            var state = cycle.Reverse.RunId.Length > 0 ? cycle.Reverse : cycle.Forward;
            IReadOnlyList<double> source = state.Collecting.Count > 0 ? state.Collecting : state.Samples;
            if (source.Count == 0) return ([], 0);
            int length = Math.Min(1024, source.Count); var result = new double[length];
            for (int i = 0; i < length; i++) result[i] = source[(int)((long)i * (source.Count - 1) / Math.Max(1, length - 1))];
            return (result, source.Count / Math.Max(1, state.SampleRate));
        }
    }
    public async Task HandlePlcAsync(PlcEvent value, ProductionSettings settings, CancellationToken ct = default)
    {
        await controls.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (string.IsNullOrWhiteSpace(value.SourceSession) || value.Sequence == 0 || string.IsNullOrWhiteSpace(value.CycleKey))
                throw new ArgumentException("PLC 事件必须包含会话、序号和周期身份。");
            if (plcSequences.TryGetValue(value.SourceSession, out var seen) && value.Sequence <= seen.Sequence)
            {
                if (value.Sequence == seen.Sequence && value == seen.Event) return;
                throw new InvalidOperationException("PLC 事件序号回退或相同序号内容不同。");
            }
            MotorCycle cycle;
            lock (gate)
            {
                if (value.Kind == PlcEventKind.ProductArrived)
                {
                    if (current.TryGetValue(value.Station, out var previous) && !previous.MechanicalEnded && previous.Error is null)
                        throw new InvalidOperationException("该工位上一件机械检测尚未结束。");
                    var pendingCycles = scopes.Values.Select(x => x.Cycle).Distinct().Where(x => !x.BackgroundComplete && x.MechanicalEnded).OrderBy(x => x.Started).ToArray();
                    if (pendingCycles.Length >= 16)
                    {
                        var retired = pendingCycles[0]; retired.Error = "后台结果积压超过上限；原始 Run 归档保留，本件标记未判定。";
                        Save(retired); Message?.Invoke(retired.Error);
                    }
                    foreach (var pair in scopes.Where(x => x.Value.Cycle.MechanicalEnded && x.Value.Cycle.BackgroundComplete).ToArray())
                    {
                        scopes.Remove(pair.Key); retiredScopes.Add(pair.Key); retiredOrder.Enqueue(pair.Key);
                        if (retiredOrder.Count > 1024) retiredScopes.Remove(retiredOrder.Dequeue());
                    }
                    cycle = new MotorCycle(Guid.NewGuid().ToString("N"), value.CycleKey, value.Station, clock(), settings);
                    current[value.Station] = cycle;
                }
                else if (!current.TryGetValue(value.Station, out cycle!) || cycle.CycleKey != value.CycleKey)
                    throw new InvalidOperationException("PLC 周期与工位当前产品不匹配。");
            }
            if (value.Kind is PlcEventKind.ForwardStarted or PlcEventKind.ReverseStarted)
            {
                if (!acquisition.IsReady) throw new InvalidOperationException("采集会话未就绪。");
                if (invalidRun == acquisition.RunId) throw new InvalidOperationException("当前运行采集边界异常，请断开重连后再采集。");
                var direction = cycle.Direction(value.Kind == PlcEventKind.ForwardStarted ? MotorDirection.Forward : MotorDirection.Reverse);
                lock (gate)
                {
                    if (window is not null || direction.RunId.Length > 0 || cycle.MechanicalEnded)
                        throw new InvalidOperationException("已有采集窗口或本方向已触发。");
                    if (direction.Direction == MotorDirection.Reverse && !cycle.Forward.WaveformComplete)
                        throw new InvalidOperationException("正转采集尚未完整结束。");
                    direction.RunId = acquisition.RunId;
                    direction.StabilityAtStart = stability(value.Station);
                    window = (cycle, direction); // Bind identity BEFORE FireTrigger; frames may arrive before its reply.
                }
                audio.Select(value.Station);
                try { await acquisition.TriggerAsync(ct).ConfigureAwait(false); }
                catch (Exception ex)
                {
                    lock (gate) { cycle.Error = "采集触发结果不确定：" + ex.Message; direction.Error = cycle.Error; direction.WaveformReady.TrySetException(ex); window = null; }
                    audio.Select(null); Save(cycle);
                    // An ambiguous trigger must not be rebound to a later product.
                    await acquisition.DisconnectAsync().ConfigureAwait(false);
                    throw;
                }
                var watcher = WatchCaptureAsync(cycle, direction);
                lock (gate) watchers.Add(watcher);
                _ = watcher.ContinueWith(_ => { lock (gate) watchers.Remove(watcher); }, TaskScheduler.Default);
            }
            else if (value.Kind == PlcEventKind.Changeover)
            {
                lock (gate) if (!cycle.Forward.WaveformComplete || window is not null || cycle.MechanicalEnded)
                    throw new InvalidOperationException("当前不在正转完成后的换向阶段。");
                audio.Select(value.Station); // Continuous source, not the now-closed forward Scope.
            }
            else if (value.Kind == PlcEventKind.TestEnded)
            {
                lock (gate)
                {
                    cycle.MechanicalEnded = true;
                    if (!cycle.Reverse.WaveformComplete)
                    {
                        cycle.Error = "机械检测已结束，但反转三秒数据未完整收到。";
                        if (window?.Cycle == cycle) { invalidRun = acquisition.RunId; window.Value.Direction.WaveformReady.TrySetException(new IOException(cycle.Error)); window = null; }
                    }
                }
                if (audio.SelectedStation == value.Station) audio.Select(null);
            }
            plcSequences[value.SourceSession] = (value.Sequence, value);
            Message?.Invoke($"{value.Station} 工位 {value.Kind} · 周期 {value.CycleKey}");
            Save(cycle);
        }
        finally { controls.Release(); }
    }
    private void OnContinuous(SignalFrame frame)
    {
        audio.Push(frame); // Audio gets the original batch before display throttling and stability analysis.
        lock (gate) latest[frame.Station] = (clock(), frame);
    }
    private void OnCaptured(CaptureFrame frame)
    {
        MotorCycle? cycle = null;
        lock (gate)
        {
            if (retiredScopes.Contains((frame.RunId, frame.ScopeId))) return;
            if (!scopes.TryGetValue((frame.RunId, frame.ScopeId), out var bound))
            {
                if (window is not { } pending || pending.Direction.RunId != frame.RunId)
                    throw new InvalidDataException("未知采集 Scope，拒绝关联到当前工位。");
                bound = pending; bound.Direction.ScopeId = frame.ScopeId;
                scopes.Add((frame.RunId, frame.ScopeId), bound);
            }
            cycle = bound.Cycle;
            if (frame.Station != cycle.Station) return; // Inactive channel belongs to the same Scope, never to the other product.
            var direction = bound.Direction;
            if (direction.Error is not null) return;
            try
            {
                var boundary = direction.Boundaries.GetValueOrDefault(frame.Part);
                if (boundary.Ended || (!boundary.Started && !frame.Starts) || (boundary.Started && frame.Starts))
                    throw new InvalidDataException("采集端点 starts/ends 重复或缺失。");
                direction.Boundaries[frame.Part] = (true, frame.Ends);
                if (frame.Generation.Length > 0 && direction.PartGenerations.GetValueOrDefault(frame.Part) != frame.Generation)
                {
                    direction.PartGenerations[frame.Part] = frame.Generation;
                    if (frame.Part == CapturePart.OriginalImage) direction.Original = null;
                    if (frame.Part == CapturePart.OverlayImage) direction.Overlay = null;
                    if (frame.Part == CapturePart.Prediction) direction.ImagePassed = null;
                }
                if (frame.Signal is { } signal)
                {
                    if (signal.Unit != "g" || signal.SampleRate <= 0 || !double.IsFinite(signal.SampleRate)
                        || signal.Samples.Any(x => !double.IsFinite(x))) throw new InvalidDataException("正式采集需要有效的 g 波形及采样率。");
                    if (direction.Generation != signal.Generation || signal.Replace)
                    { direction.Collecting.Clear(); direction.Generation = signal.Generation; direction.NextIndex = signal.StartIndex; direction.SampleRate = signal.SampleRate; }
                    if (signal.StartIndex != direction.NextIndex || signal.SampleRate != direction.SampleRate)
                        throw new InvalidDataException("正式采集样本索引或采样率不连续。");
                    if (direction.Collecting.Count + signal.Samples.Length > signal.SampleRate * 3 + 1)
                        throw new InvalidDataException("正式采集超过三秒上限。");
                    direction.Collecting.AddRange(signal.Samples); direction.NextIndex += signal.Samples.Length;
                }
                if (frame.Part == CapturePart.Signal && frame.Ends)
                {
                    if (direction.SampleRate <= 0 || Math.Abs(direction.Collecting.Count - direction.SampleRate * 3) > 1)
                        throw new InvalidDataException("正式采集未达到完整三秒。");
                    direction.Samples = direction.Collecting.ToArray(); direction.Collecting.Clear(); direction.WaveformComplete = true;
                    if (window?.Direction == direction) window = null;
                    direction.WaveformReady.TrySetResult(); // Never await images, SVM, or a file writer here.
                }
                if (frame.Part == CapturePart.OriginalImage) { if (frame.Image is not null) direction.Original = frame.Image; direction.OriginalEnded = frame.Ends; }
                if (frame.Part == CapturePart.OverlayImage) { if (frame.Image is not null) direction.Overlay = frame.Image; direction.OverlayEnded = frame.Ends; }
                if (frame.Part == CapturePart.Prediction) { if (frame.PredictionPresent || frame.Passed.HasValue) direction.ImagePassed = frame.Passed; direction.PredictionEnded = frame.Ends; }
                if (cycle.Forward.WaveformComplete && cycle.Reverse.WaveformComplete && !cycle.SvmQueued && cycle.Settings.FullAnalysis)
                {
                    cycle.SvmQueued = true;
                    if (cycle.Forward.SampleRate != cycle.Reverse.SampleRate) cycle.Svm = new SvmResult(null, Error: "正反转采样率不同。");
                    else if (!analysis.Writer.TryWrite(cycle)) cycle.Svm = new SvmResult(null, Error: "综合指标分类 后台队列已满。");
                }
            }
            catch (Exception ex)
            {
                direction.Error = ex.Message; direction.WaveformReady.TrySetException(ex);
                if (window?.Direction == direction) { invalidRun = acquisition.RunId; window = null; }
            }
        }
        if (cycle is not null && (frame.Ends || cycle.Error is not null)) Save(cycle);
    }
    private async Task WatchCaptureAsync(MotorCycle cycle, DirectionState direction)
    {
        try
        {
            await direction.WaveformReady.Task.WaitAsync(TimeSpan.FromSeconds(10), lifetime.Token).ConfigureAwait(false);
            await Task.Delay(TimeSpan.FromSeconds(60), lifetime.Token).ConfigureAwait(false);
            lock (gate) if (!direction.AnalysisComplete && direction.Error is null) direction.Error = "图片推理结果未完整返回（60秒）。";
            Save(cycle);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            lock (gate) { direction.Error ??= ex.Message; if (window?.Direction == direction) { invalidRun = acquisition.RunId; window = null; } }
            Message?.Invoke("采集异常：" + ex.Message); Save(cycle);
        }
    }
    private async Task AnalyzeAsync()
    {
        await foreach (var cycle in analysis.Reader.ReadAllAsync())
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                timeout.CancelAfter(TimeSpan.FromSeconds(120));
                var result = await svm.InferAsync(cycle.Forward.Samples, cycle.Reverse.Samples, cycle.Forward.SampleRate, timeout.Token).ConfigureAwait(false);
                lock (gate) cycle.Svm = result;
            }
            catch (Exception ex) { lock (gate) cycle.Svm = new SvmResult(null, Error: ex.Message); Message?.Invoke("综合指标分类 未完成：" + ex.Message); }
            Save(cycle);
        }
    }
    private void Save(MotorCycle cycle)
    {
        InspectionRecord snapshot;
        lock (gate) snapshot = cycle.Snapshot();
        if (!repository.Enqueue(snapshot)) Message?.Invoke("业务记录队列已满，本件记录未保存：" + cycle.Id);
    }
    public void MarkDisconnected(string reason)
    {
        audio.Select(null);
        lock (gate)
        {
            foreach (var cycle in scopes.Values.Select(x => x.Cycle).Concat(current.Values).Distinct())
            {
                if (cycle.Verdict is "OK" or "NG") continue;
                cycle.Error ??= reason;
                cycle.Forward.WaveformReady.TrySetException(new IOException(reason)); cycle.Reverse.WaveformReady.TrySetException(new IOException(reason));
                Save(cycle);
            }
            window = null;
        }
    }
    public async ValueTask DisposeAsync()
    {
        if (disposed) return;
        disposed = true; audio.Select(null);
        acquisition.Continuous -= OnContinuous; acquisition.Captured -= OnCaptured;
        await lifetime.CancelAsync(); analysis.Writer.TryComplete();
        Task[] pending; lock (gate) pending = watchers.ToArray();
        await Task.WhenAll(pending).ConfigureAwait(false);
        await analyzer.ConfigureAwait(false); lifetime.Dispose(); controls.Dispose();
    }
}
