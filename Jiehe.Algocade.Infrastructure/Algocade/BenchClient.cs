using Algocade.Workflow.Protocol;
using Jiehe.Algocade.Core;
using Jiehe.Algocade.Core.Interfaces;
using Jiehe.Algocade.Core.Models;
using Jiehe.Algocade.Core.Services;
using Jiehe.Algocade.Infrastructure.Audio;
using Jiehe.Algocade.Infrastructure.Logging;

namespace Jiehe.Algocade.Infrastructure.Algocade;

public sealed record LiveSignalState(double SampleRate,string Source,string Channel,double Peak,double Rms,string Mode);

public interface IBenchClient : IAsyncDisposable
{
    WorkflowProfile Profile { get; }
    BenchDiagnostics Diagnostics { get; }
    bool IsReady { get; }
    bool IsConnected { get; }
    bool IsListening { get; }
    bool ListeningWindowOpen { get; }
    bool IsStable { get; }
    string RunId { get; }
    string DiagnosticDirectory { get; }
    DateOnly? ArchiveDate { get; set; }
    string? Error { get; }
    CaptureTiming? LastTiming { get; }
    DateTimeOffset? LastContinuous { get; }
    LiveSignalState? LiveSignal { get; }
    event Action<string>? Message;
    event Action? WaveformCompleted;
    event Action<MotorDirection>? CaptureStarted;
    string StabilityStatus { get; }
    void ResetStability();
    void ConfigureDetection(DetectionRules? rules) { }
    Task ConnectAsync(CancellationToken ct);
    Task ConnectIdleAsync(CancellationToken ct);
    Task<CaptureResult> CaptureAsync(string serial, MotorDirection direction, CancellationToken ct);
    LiveWaveformSnapshot Preview();
    void Listen(bool enabled, double volume,double gain=100);
}

public sealed class BenchClient : IBenchClient
{
    private readonly string root;
    private readonly string? nativeArchiveRoot;
    private readonly List<CaptureResult> nativeCaptures = [];
    private readonly WorkflowSession session;
    private readonly IAudioMonitor audio;
    private readonly object gate = new();
    private BenchDiagnosticLog? log;
    private Task? observation, disposal;
    private bool closing, listening,listenRequested,listenWindow,formalPreview;
    private double listenVolume=.3,listenGain=100;
    private MotorDirection captureDirection;
    private readonly LiveWaveformPreview preview=new();
    private LiveSignalState? liveSignal;
    private DateTimeOffset? last;
    private string? error;
    private Task<CaptureResult>? captureTask;
    private DetectionRules? detectionRules;
    public CaptureTiming? LastTiming { get; private set; }
    public WorkflowProfile Profile { get; }
    public BenchDiagnostics Diagnostics { get; }
    public bool IsReady => session.IsReady && !closing;
    public bool IsConnected => session.IsConnected && !closing;
    public bool IsListening {get{lock(gate)return listening;}}
    public bool ListeningWindowOpen {get{lock(gate)return listenWindow&&!closing;}}
    public bool IsStable=>stability.IsStable(Profile.Station);
    public string RunId => session.RunId;
    public string DiagnosticDirectory => log?.DirectoryPath ?? "";
    public DateOnly? ArchiveDate { get; set; }
    public string? Error => audio.Error ?? log?.Error ?? error;
    public DateTimeOffset? LastContinuous { get { lock (gate) return last; } }
    public LiveSignalState? LiveSignal { get {lock(gate)return liveSignal;} }
    public event Action<string>? Message;
    public event Action? WaveformCompleted;
    public event Action<MotorDirection>? CaptureStarted;
    private readonly StabilityMonitor stability=new();
    public string StabilityStatus=>stability.GetStatus(Profile.Station);
    public void ResetStability()=>stability.Reset(Profile.Station);
    public BenchClient(string project, string root, WorkflowProfile profile, double lateThresholdMs = 100,
        IRuntimeTransport? transport = null, IAudioMonitor? audio = null, BenchDiagnostics? diagnostics = null, string? nativeArchiveRoot = null)
    {
        this.nativeArchiveRoot = nativeArchiveRoot;
        this.root = root; Profile = profile; Diagnostics = diagnostics ?? new(lateThresholdMs: lateThresholdMs);
        detectionRules = profile.BoxOutput?.Rules;
        this.audio = audio ?? new WindowsAudioMonitor(Diagnostics);
        session = new WorkflowSession(transport ?? new GrpcRuntimeTransport(project, archiveRoot: nativeArchiveRoot, profile: profile),
            Dispatch, profile, (folder, serial, direction, runId, workflow) =>
                new Jiehe.Algocade.Infrastructure.Compatibility.CaptureArchive(folder, serial, direction, runId, CaptureProfile(workflow), writeTdms: nativeArchiveRoot is null));
        session.Message += Log; session.CaptureTriggering += OnCaptureTriggering;
    }
    private WorkflowProfile? CaptureProfile(WorkflowProfile? workflow)
    {
        // Called under WorkflowSession's gate: never acquire the audio/client gate in the reverse order.
        var rules = Volatile.Read(ref detectionRules);
        return workflow?.BoxOutput is {} output ? workflow with { BoxOutput = output with { Rules = rules } } : workflow;
    }
    public void ConfigureDetection(DetectionRules? rules)
    {
        rules?.Validate();
        lock(gate)
        {
            if(closing || captureTask is {IsCompleted:false}) throw new InvalidOperationException("采集中不能修改二次判定参数。");
            Volatile.Write(ref detectionRules, rules);
        }
        Log(rules is null ? "本轮目标检测二次判定已关闭。" : $"本轮目标检测二次判定已启用：原框宽>{rules.WidthPixels}像素或长>{rules.LengthPixels}像素或面积>{rules.AreaPixels}像素²保留；原框宽上限={rules.MaxWidthPixels?.ToString()??"关闭"}、长上限={rules.MaxLengthPixels?.ToString()??"关闭"}、面积上限={rules.MaxAreaPixels?.ToString()??"关闭"}，任一严格超上限直接NG；交集面积/较小框面积≥25%融合；融合后NG框≥{rules.NgBoxCount}个判NG。");
    }
    private void OnCaptureTriggering()
    {
        preview.BeginCapture();
        lock(gate){formalPreview=true;listenWindow=true;}
        ApplyListening();
        Diagnostics.BeginCapture();
        CaptureStarted?.Invoke(captureDirection);
        Log($"{Profile.Station}采集触发请求发送：开始本方向3秒保存窗口（最终边界以Scope和样本数为准）。");
    }
    private void Log(string value) { log?.Message(value); Message?.Invoke(value); }
    public Task ConnectIdleAsync(CancellationToken ct)=>ConnectCoreAsync(false,ct);
    public Task ConnectAsync(CancellationToken ct)=>ConnectCoreAsync(true,ct);
    private async Task ConnectCoreAsync(bool startData,CancellationToken ct)
    {
        try
        {
            if (nativeArchiveRoot is not null) Directory.CreateDirectory(nativeArchiveRoot);
            if(startData)log??=new BenchDiagnosticLog(root,Profile,Diagnostics);
            Log(Profile.BoxOutput is null ? "目标检测：沿用工程passed；框列表接口尚未启用。"
                : detectionRules is {} rules ? $"目标检测：像素二次判定及重绘已启用，NG框达到{rules.NgBoxCount}个判NG；不订阅工程叠加图。"
                : "目标检测：原生框列表及上位机重绘已启用；二次判定未启用，沿用原模型有框NG、无框OK口径。");
            await (startData?session.StartAsync():session.ConnectIdleAsync()).WaitAsync(ct).ConfigureAwait(false);
            observation??=ObserveEndAsync();
        }
        catch (Exception ex)
        {
            error = ex.Message;
            Diagnostics.RuntimeError(ex.GetBaseException().Message);
            try { await DisposeAsync(); } catch (Exception cleanup) { throw new AggregateException(ex, cleanup); }
            throw;
        }
    }
    private async Task ObserveEndAsync()
    {
        try { await session.Completion.ConfigureAwait(false); if (!closing) error = "采集会话已结束"; }
        catch (Exception ex) { error = ex.GetBaseException().Message; Diagnostics.RuntimeError(error); Log("采集会话异常：" + error); }
        finally { Diagnostics.SourceStopped(); Listen(false,0); }
    }
    private void Dispatch(DataUpdate update)
    {
        if (update.EndpointId == Profile.Continuous && update.Signal is { } signal)
        {
            if (closing) return;
            string unit = signal.Measurement?.Unit ?? update.DataDescriptor?.Value?.Measurement?.Unit ?? update.DataDescriptor?.Value?.Unit ?? "";
            if (unit != "g" || !double.IsFinite(signal.SampleRateHz) || signal.SampleRateHz <= 0)
                throw new InvalidDataException("连续标定信号必须提供有效g单位和采样率。");
            var values = signal.Samples.ToArray();
            if (signal.SampleRateHz is < 1000 or > 192000 || values.Any(x => !double.IsFinite(x)))
                throw new InvalidDataException("连续波形采样率越界或存在非有限样本。");
            audio.Push(new SignalFrame(Profile.Station, update.RunId, update.Scope?.Id ?? "", update.GenerationId,
                signal.StartSampleIndex, signal.SampleRateHz, values, update.Mode == UpdateMode.Replace,
                update.Scope?.Starts == true, update.Scope?.Ends == true, unit));
            stability.Push(new SignalFrame(Profile.Station,update.RunId,update.Scope?.Id??"",update.GenerationId,signal.StartSampleIndex,signal.SampleRateHz,values,update.Mode==UpdateMode.Replace,update.Scope?.Starts==true,update.Scope?.Ends==true,unit));
            Diagnostics.Continuous(signal.StartSampleIndex, values.Length, signal.SampleRateHz, update.GenerationId, update.Mode == UpdateMode.Replace);
            if (values.Length > 0)
            {
                bool show;lock(gate)show=formalPreview;
                if(show)preview.Push(values,signal.SampleRateHz,signal.StartSampleIndex,update.GenerationId,update.Mode==UpdateMode.Replace);
                var state=new LiveSignalState(signal.SampleRateHz,signal.Source,Profile.Channel,values.Max(x=>Math.Abs(x)),Math.Sqrt(values.Sum(x=>x*x)/values.Length),update.Mode.ToString());
                bool first;lock(gate){first=liveSignal is null;liveSignal=state;last=DateTimeOffset.UtcNow;}
                if(first)Log($"连续波形已到达：{state.Source} / {state.Channel}，{state.SampleRate:0}Hz，{state.Mode}，峰值{state.Peak:G5}g");
            }
        }
        else if (update.EndpointId == Profile.Signal && update.Signal is { } captured)
        {
            Diagnostics.CaptureSignal(captured.Samples.Count, captured.SampleRateHz, update.GenerationId,
                update.Mode == UpdateMode.Replace, update.Scope?.Ends == true);
            if(update.Scope?.Kind=="capture"&&captured.Samples.Count>0&&double.IsFinite(captured.SampleRateHz)&&captured.SampleRateHz is >0 and <=192000&&captured.Samples.All(double.IsFinite))
                preview.PushCaptured(captured.Samples.ToArray(),captured.SampleRateHz,captured.StartSampleIndex,update.GenerationId,update.Mode==UpdateMode.Replace);
        }
        else if (update.EndpointId == Profile.Signal && update.Scope?.Ends == true)
            Diagnostics.CaptureSignal(0, 1, update.GenerationId, false, true);
        if (update.Scope is { Kind: "capture", Ends: true } && Profile.CaptureEndpoints.Contains(update.EndpointId)) Diagnostics.CapturePartEnded(update.EndpointId, Profile.CaptureEndpoints.Length);
        if(update.EndpointId==Profile.Signal&&update.Scope is {Kind:"capture",Ends:true})
        {
            preview.EndCapture();
            if(captureDirection==MotorDirection.Reverse){lock(gate)listenWindow=false;ApplyListening();}
            Log($"{Profile.Station}波形分段结束已收到：Scope={update.Scope.Id}；推理和落盘可能仍在收尾。");
            WaveformCompleted?.Invoke();
        }
    }
    public LiveWaveformSnapshot Preview()=>preview.Read();
    public void Listen(bool enabled, double volume,double gain=100)
    {
        lock(gate){listenRequested=enabled;listenVolume=volume;listenGain=gain;}
        ApplyListening();
    }
    private void ApplyListening()
    {
        bool next,changed;
        lock(gate)
        {
            audio.Volume=listenVolume;audio.Gain=listenGain;
            next=listenRequested&&listenWindow&&IsReady;
            audio.Select(next?Profile.Station:null);changed=listening!=next;listening=next;
        }
        if(changed)Log(next?$"{Profile.Station}听音已启用，等待连续样本及播放缓冲就绪。":$"{Profile.Station}听音已关闭。");
    }
    public Task<CaptureResult> CaptureAsync(string serial, MotorDirection direction, CancellationToken ct)
    {
        lock (gate)
        {
            if (closing || captureTask is { IsCompleted: false }) throw new InvalidOperationException("采集或关闭正在进行。");
            captureDirection=direction;
            return captureTask = CaptureCoreAsync(serial, direction, ct);
        }
    }
    private async Task<CaptureResult> CaptureCoreAsync(string serial, MotorDirection direction, CancellationToken ct)
    {
        try
        {
            var day=ArchiveDate??DateOnly.FromDateTime(DateTime.Now);
            var result = await session.CaptureAsync(serial, direction, Path.Combine(root, "采集", day.ToString("yyyyMMdd",System.Globalization.CultureInfo.InvariantCulture), Profile.Station + "工位"), ct).ConfigureAwait(false);
            if (nativeArchiveRoot is not null) nativeCaptures.Add(result);
            if (result.Detection is not null) Diagnostics.HostAnalysisCompleted();
            var timing = Diagnostics.FinishCapture(serial, result.ScopeId, result.Samples, result.SampleRate, true);
            LastTiming = timing;
            log?.Capture(timing);
            string completion = nativeArchiveRoot is null
                ? "本方向采集、分析及原始文件落盘完成"
                : "本方向采集及分析完成，等待 Algocade 提交原生归档";
            Log($"{Profile.Station}{completion}：Scope={result.ScopeId}，点数={result.Samples}，采样率={result.SampleRate:0}Hz。");
            if (result.Detection is { } detection)
                Log($"{Profile.Station} {direction} Run={result.RunId} Scope={result.ScopeId}：目标检测原始框={detection.NormalizedBoxes.Length}，尺寸超限框={(detection.SecondaryApplied?detection.Candidates.Count(c=>c.Accepted).ToString():"未启用二次判定")}，融合后NG框={detection.NgBoxCount?.ToString()??"未启用二次判定"}；{detection.Reason}；框记录={result.DetectionJson}");
            try { await File.WriteAllTextAsync(Path.Combine(result.Directory, "timing.json"), System.Text.Json.JsonSerializer.Serialize(timing)).ConfigureAwait(false); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { error = "原始数据已保存，但诊断时序文件写入失败：" + ex.Message; Diagnostics.RuntimeError(error); Log(error); }
            return result;
        }
        catch (Exception ex)
        {
            if (ex is OperationCanceledException && !Diagnostics.HasPendingCapture) throw;
            LastTiming = Diagnostics.FinishCapture(serial, "", 0, 0, false, ex.GetBaseException().Message);
            log?.Capture(LastTiming);
            throw;
        }
    }
    private async Task PublishNativeReferencesAsync()
    {
        await Jiehe.Algocade.Infrastructure.Compatibility.NativeCapturePublisher.PublishAsync(
            nativeArchiveRoot!, session.CommittedArchivePath, session.RunId, Profile, nativeCaptures);
        Log("Algocade 原生归档已完整保存到各方向采集目录。");
    }
    public ValueTask DisposeAsync()
    {
        lock (gate) { closing = true; return new(disposal ??= CloseAsync()); }
    }
    private async Task CloseAsync()
    {
        Diagnostics.SourceStopped(); Listen(false,0); List<Exception> failures = [];
        try { await session.CloseAsync().ConfigureAwait(false); } catch (Exception ex) { failures.Add(ex); }
        if (observation is not null) await observation.ConfigureAwait(false);
        if (captureTask is not null)
        {
            try { await captureTask.ConfigureAwait(false); }
            catch (OperationCanceledException) when (!Diagnostics.HasPendingCapture) { }
            catch (Exception ex) { failures.Add(ex); }
        }
        if (nativeCaptures.Count > 0)
        {
            try { await PublishNativeReferencesAsync().ConfigureAwait(false); }
            catch (Exception ex) { failures.Add(ex); }
        }
        try { await audio.DisposeAsync().ConfigureAwait(false); } catch (Exception ex) { failures.Add(ex); }
        try {await stability.DisposeAsync().ConfigureAwait(false);}catch(Exception ex){failures.Add(ex);}
        if (log is not null)
        {
            await log.DisposeAsync().ConfigureAwait(false);
            if (log.Error is { } loggingError) failures.Add(new IOException(loggingError));
        }
        session.Message -= Log; session.CaptureTriggering -= OnCaptureTriggering;
        if (failures.Count > 0) throw new AggregateException(failures);
    }
}
