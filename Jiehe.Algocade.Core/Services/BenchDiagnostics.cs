using System.Diagnostics;
using System.Collections.Concurrent;

namespace Jiehe.Algocade.Core.Services;

public sealed record BenchSnapshot(double ObservedSeconds, long Batches, long SourceSamples, long MissingSourceSamples,
    long SourceLateIntervals, double MaxSourceGapMs, double MaxSourceLagMs, double ListeningSeconds,
    long AudioReads, long Underruns, long MissingAudioSamples, long StartupMissingAudioSamples, long DroppedAudioSamples,
    long LateAudioCallbacks, double MaxAudioCallbackGapMs, long AudioErrors, long DiagnosticWriteDrops,
    long RuntimeErrors, long CompleteCaptures, long FailedCaptures, string? LastIssue)
{
    public long StallEpisodes { get; init; }
    public long StartupStallEpisodes { get; init; }
    public long IncidentDrops { get; init; }
}
public sealed record CaptureTiming(string Serial, string Scope, long Samples, double SampleRate, double ExpectedSeconds,
    double TriggerToWaveformMs, double? FirstDataLatencyMs, double? TriggerExcessMs, double? WaveformWallMs, double? WaveformExcessMs, double CompleteAndFlushMs,
    bool ReceptionLate, bool Complete, string? Error)
{
    public double? AnalysisCompleteMs { get; init; }
    public double TriggerTimestampSeconds { get; init; }
}
public sealed record StallIncident(DateTimeOffset Time, long Episode, string Kind, string Detail, bool Startup);

/// <summary>Monotonic clock and small in-memory counters only; no UI, disk, logging or device calls.</summary>
public sealed class BenchDiagnostics(Func<double>? clock = null, double lateThresholdMs = 100)
{
    private readonly object gate = new();
    private readonly Func<double> now = clock ?? (() => (double)Stopwatch.GetTimestamp() / Stopwatch.Frequency);
    private readonly double threshold = double.IsFinite(lateThresholdMs) && lateThresholdMs >= 20 ? lateThresholdMs : throw new ArgumentOutOfRangeException(nameof(lateThresholdMs));
    private double? first, previous, generationStart, listeningStart, audioStarted, previousCallback;
    private string? generation, issue;
    private long? nextSample;
    private double previousBlockMs, firstIndex, listeningSeconds, maxGap, maxLag, maxCallbackGap;
    private long batches, sourceSamples, missingSource, lateSource, reads, underruns, missingAudio, startupMissing, dropped, lateCallbacks, audioErrors, writeDrops;
    private long runtimeErrors, completeCaptures, failedCaptures;
    private double? triggerTime, firstCapture, waveEnd, analysisEnd, lastStall;
    private long episodes, startupEpisodes, incidentDrops;
    private bool sourceOverdue, episodeStartup, captureLateNoted;
    private long captureSamples;
    private double captureRate;
    private readonly HashSet<string> resultEnds = [], episodeKinds = [];
    private readonly ConcurrentQueue<StallIncident> incidents = new();
    private double firstCaptureBlockMs;
    private string captureGeneration = "";
    public double LateThresholdMs => threshold;
    public bool HasPendingCapture { get { lock (gate) return triggerTime.HasValue; } }
    public void SourceStopped() { lock (gate) { previous = null; sourceOverdue = false; } }
    public IEnumerable<StallIncident> DrainIncidents() { while (incidents.TryDequeue(out var value)) yield return value; }
    private void Incident(string kind, string detail, bool startup = false)
    {
        double time = now();
        if (lastStall is null || time - lastStall > .2)
        { episodes++; episodeStartup=false; episodeKinds.Clear(); }
        if(startup&&!episodeStartup){startupEpisodes++;episodeStartup=true;}
        lastStall = time; issue = detail;
        if (!episodeKinds.Add(kind)) return;
        if (incidents.Count >= 1024) { incidentDrops++; return; }
        incidents.Enqueue(new(DateTimeOffset.Now, episodes, kind, detail, startup));
    }
    private void SourceTimeout(double time)
    {
        if (!sourceOverdue && previous is { } last && (time - last) * 1000 > Math.Max(threshold, 3 * previousBlockMs))
        { sourceOverdue = true; lateSource++; Incident("source-gap", "连续数据到达间隔超限"); }
    }
    public void Continuous(long index, int count, double rate, string id, bool replace)
    {
        if (count == 0) return;
        if (!double.IsFinite(rate) || rate <= 0) throw new ArgumentException("连续数据采样率无效。");
        lock (gate)
        {
            double time = now(); first ??= time;
            if (previous is { } last)
            {
                double gap = (time - last) * 1000; maxGap = Math.Max(maxGap, gap);
                if (gap > Math.Max(threshold, 3 * previousBlockMs) && !sourceOverdue) { lateSource++; Incident("source-gap", "连续数据到达间隔超限"); }
            }
            if (generation != id || replace)
            { generation = id; nextSample = null; generationStart = time; firstIndex = index; }
            if (nextSample is { } expected && index != expected)
            { missingSource += Math.Abs(index - expected); Incident("sample-index", "连续样本索引不连续"); }
            double lag = (time - generationStart!.Value - (index - firstIndex) / rate) * 1000;
            maxLag = Math.Max(maxLag, lag);
            sourceOverdue = false; previous = time; previousBlockMs = count / rate * 1000;
            nextSample = index + count; batches++; sourceSamples += count;
        }
    }
    public void AudioStarted()
    { lock (gate) { listeningStart ??= now(); audioStarted = now(); previousCallback = null; } }
    public void AudioStopped()
    { lock (gate) { if (listeningStart is { } value) listeningSeconds += now() - value; listeningStart = null; audioStarted = null; previousCallback = null; } }
    public void AudioRead(int requested, int available)
    {
        lock (gate)
        {
            if (audioStarted is null) return;
            reads++; long missing = requested - available;
            if (missing <= 0) return;
            if (now() - audioStarted.Value < .2) { startupMissing += missing; Incident("audio-underrun", "启播200ms内缺样", true); return; }
            underruns++; missingAudio += missing; Incident("audio-underrun", "播放缓冲缺样（已补零）");
        }
    }
    public void AudioDropped(int count) { lock (gate) { dropped += count; Incident("audio-overflow", "播放积压，已丢弃旧音频", audioStarted is null || now() - audioStarted.Value < .2); } }
    public void AudioCallback(int requestedOutputSamples)
    {
        lock (gate)
        {
            if (audioStarted is null) return;
            double time = now();
            if (previousCallback is { } previousTime)
            {
                double gap = (time - previousTime) * 1000; maxCallbackGap = Math.Max(maxCallbackGap, gap);
                if (time - audioStarted.Value >= .2 && gap > Math.Max(threshold, requestedOutputSamples / 48000.0 * 3000))
                { lateCallbacks++; Incident("audio-callback", "音频输出供数回调间隔超限"); }
            }
            previousCallback = time;
        }
    }
    public void AudioError(string error) { lock (gate) { audioErrors++; issue = error; } }
    public void DiagnosticWriteDropped() { lock (gate) { writeDrops++; issue = "诊断日志队列积压"; } }
    public void RuntimeError(string error) { lock (gate) { runtimeErrors++; issue = error; } }
    public void BeginCapture()
    { lock (gate) { triggerTime = now(); firstCapture = waveEnd = analysisEnd = null; resultEnds.Clear(); firstCaptureBlockMs = 0; captureGeneration = ""; captureSamples=0;captureRate=0;captureLateNoted=false; } }
    public void CapturePartEnded(string endpoint, int expectedParts = 4)
    {
        lock (gate)
        {
            if (triggerTime is null) return;
            resultEnds.Add(endpoint);
            if (resultEnds.Count == expectedParts) analysisEnd ??= now();
        }
    }
    public void HostAnalysisCompleted()
    {
        // Receiving three endpoints is not the end of the host's review, redraw and audit work.
        lock (gate) { if (triggerTime is not null) analysisEnd = now(); }
    }
    public void CaptureSignal(int count, double rate, string id, bool replace, bool ends)
    {
        lock (gate)
        {
            if (triggerTime is null) return;
            if (captureGeneration != id || replace) { captureGeneration = id; firstCapture = null; firstCaptureBlockMs = 0;captureSamples=0; }
            if(count>0){captureSamples+=count;captureRate=rate;}
            if (count > 0 && firstCapture is null) { firstCapture = now(); firstCaptureBlockMs = count / rate * 1000; }
            if (ends)
            {
                waveEnd = now();
                if(captureRate>0&&captureSamples>0&&((waveEnd.Value-triggerTime.Value-captureSamples/captureRate)*1000>threshold||
                    firstCapture is { } firstData&&(waveEnd.Value-firstData)*1000+firstCaptureBlockMs-captureSamples/captureRate*1000>threshold))
                {Incident("capture-late","采集接收耗时超过理论窗口及阈值");captureLateNoted=true;}
            }
        }
    }
    public CaptureTiming FinishCapture(string serial, string scope, long samples, double rate, bool complete, string? error = null)
    {
        lock (gate)
        {
            if (complete) completeCaptures++; else { failedCaptures++; issue = error ?? "采集未完成"; }
            double time = now(), started = triggerTime ?? time;
            double? wall = firstCapture is { } f && waveEnd is { } w ? (w - f) * 1000 + firstCaptureBlockMs : null;
            double? excess = rate > 0 ? wall - samples / rate * 1000 : null;
            double? triggerExcess = waveEnd is { } end && rate > 0 ? (end - started - samples / rate) * 1000 : null;
            bool late = (excess is { } extra && extra > threshold) || (triggerExcess is { } extraTrigger && extraTrigger > threshold);
            if (late&&!captureLateNoted) Incident("capture-late", "采集接收耗时超过理论窗口及阈值");
            var result = new CaptureTiming(serial, scope, samples, rate, rate > 0 ? samples / rate : 0,
                ((waveEnd ?? time) - started) * 1000, firstCapture is { } firstData ? (firstData - started) * 1000 : null,
                triggerExcess, wall, excess, (time - started) * 1000,
                late, complete, error) { AnalysisCompleteMs = analysisEnd is { } a ? (a - started) * 1000 : null, TriggerTimestampSeconds = started };
            triggerTime = null; return result;
        }
    }
    public BenchSnapshot Snapshot()
    {
        lock (gate)
        {
            double time = now();
            SourceTimeout(time);
            return new(first is { } start ? time - start : 0, batches, sourceSamples, missingSource, lateSource, maxGap, maxLag,
                listeningSeconds + (listeningStart is { } l ? time - l : 0), reads, underruns, missingAudio, startupMissing,
                dropped, lateCallbacks, maxCallbackGap, audioErrors, writeDrops, runtimeErrors, completeCaptures, failedCaptures, issue)
                { StallEpisodes = episodes, StartupStallEpisodes = startupEpisodes, IncidentDrops = incidentDrops };
        }
    }
}
