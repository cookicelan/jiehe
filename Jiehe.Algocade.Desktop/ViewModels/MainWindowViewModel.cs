using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Diagnostics;
using Avalonia.Media.Imaging;
using Jiehe.Algocade.Core;
using Jiehe.Algocade.Core.Models;
using Jiehe.Algocade.Core.Services;
using Jiehe.Algocade.Infrastructure.Algocade;
using Jiehe.Algocade.Infrastructure.Persistence;
using Jiehe.Algocade.Infrastructure.Logging;
using Jiehe.Algocade.Core.Motion;
using Jiehe.Algocade.Core.Interfaces;

namespace Jiehe.Algocade.Desktop.ViewModels;

public sealed partial class MainWindowViewModel : ObservableObject, IAsyncDisposable
{
    private readonly BenchSettingsStore store;
    private readonly Func<WorkflowProfile, BenchSettings, IBenchClient> factory;
    private readonly ConcurrentQueue<string> pendingLogs = new();
    private readonly ConcurrentQueue<(string Line,bool IsError)> earlyFileLogs = new();
    private SessionFileLog? fileLog;
    private bool automatic, logsExpanded;
    private int autoRounds;
    private string automaticDirectory = "";
    private IBenchClient? client;
    private CancellationTokenSource? preparation, repetitions;
    private Task? connectionTask, testTask, disposal;
    private bool connected, busy, testing, closed;
    private bool listeningEnabled = true;
    private int station, repeatCount = 1, direction;
    private double intervalSeconds = .2, lateThresholdMs = 100, volume = 30,listeningGain=100;
    private string storageRoot = "", testLabel = "采集听音验证";
    private string status = "等待自动连接设备", cardStatus = "未连接", audioStatus = "静音", lastTimingText = "尚未采集";
    private string diagnosticDirectory = "";
    private int completed, receptionLate;
    private double[] waveform = [];
    private bool settingsVisible;
    private BenchSnapshot? finalSnapshot;
    public StationViewModel A { get; } = new(StationId.A);
    public StationViewModel B { get; } = new(StationId.B);
    private StationViewModel Station(StationId value) => value == StationId.A ? A : B;
    private DirectionViewModel SelectedResult => Station(client?.Profile.Station ?? (SelectedStation == 0 ? StationId.A : StationId.B)).Direction(SelectedDirection == 0 ? MotorDirection.Forward : MotorDirection.Reverse);
    public IReadOnlyList<string> StationOptions { get; } = ["左工位 / CH0", "右工位 / CH1"];
    public IReadOnlyList<string> DirectionOptions { get; } = ["正转数据", "反转数据"];
    public ObservableCollection<string> Logs { get; } = [];
    public int SelectedStation
    {
        get => station;
        set
        {
            if (!ConfigurationEnabled || activeFixture is not null || value is < 0 or > 1 || !Set(ref station, value)) return;
            if(MotionSelectionEnabled)SelectedMotionStation=value;
            RefreshPanels(); NotifySelectedImages();
        }
    }
    public int SelectedDirection { get => direction; set { if (!testing && value is >= 0 and <= 1 && Set(ref direction, value)) NotifySelectedImages(); } }
    public int RepeatCount { get => repeatCount; set => Set(ref repeatCount, value); }
    public double IntervalSeconds { get => intervalSeconds; set => Set(ref intervalSeconds, value); }
    public double LateThresholdMs { get => lateThresholdMs; set => Set(ref lateThresholdMs, value); }
    public double Volume { get => volume; set { if (Set(ref volume, value)) client?.Listen(EffectiveListening, value / 100,ListeningGain); } }
    public double ListeningGain { get=>listeningGain;set {if(Set(ref listeningGain,value))client?.Listen(EffectiveListening,Volume/100,value);} }
    public bool ListeningEnabled { get => listeningEnabled; set { if (Set(ref listeningEnabled, value)) client?.Listen(EffectiveListening, Volume / 100,ListeningGain); } }
    public string StorageRoot { get => storageRoot; set => Set(ref storageRoot, value); }
    public string TestLabel { get => testLabel; set => Set(ref testLabel, value); }
    public string Status { get => status; private set => Set(ref status, value); }
    public string CardStatus { get => cardStatus; private set => Set(ref cardStatus, value); }
    public string AudioStatus { get => audioStatus; private set => Set(ref audioStatus, value); }
    public string LastTimingText { get => lastTimingText; private set => Set(ref lastTimingText, value); }
    public string DiagnosticDirectory { get => diagnosticDirectory; private set => Set(ref diagnosticDirectory, value); }
    public int Completed { get => completed; private set => Set(ref completed, value); }
    public int ReceptionLate { get => receptionLate; private set => Set(ref receptionLate, value); }
    public double[] Waveform { get => waveform; private set => Set(ref waveform, value); }
    public Bitmap? OriginalImage => SelectedResult.OriginalImage;
    public Bitmap? OverlayImage => SelectedResult.OverlayImage;
    public bool SettingsVisible { get => settingsVisible; private set { if (Set(ref settingsVisible, value))Changed(nameof(IsHome)); } }
    public bool IsHome => !SettingsVisible&&!MotionPageVisible;
    public bool LogsExpanded { get => logsExpanded; set => Set(ref logsExpanded, value); }
    public int AutoRounds { get => autoRounds; set => Set(ref autoRounds, value); }
    public string LogFilePath => fileLog?.FilePath ?? "日志文件未创建，请查看运行日志中的错误";
    public string ErrorLogFilePath => fileLog?.ErrorFilePath ?? "错误日志文件未创建";
    public string LogStatus => fileLog?.Error is { } error ? "日志写入失败："+error : "正常："+LogFilePath+Environment.NewLine+"错误："+ErrorLogFilePath+(fileLog?.DroppedLines>0?$"（日志丢弃 {fileLog.DroppedLines}行）":"");
    public string AutomaticDirectory { get => automaticDirectory; private set => Set(ref automaticDirectory, value); }
    public string Connection => client?.IsConnected == true ? client.Profile.Title + " 已连接" : busy ? "处理中" : "未连接";
    public string Listening => connected && client?.IsListening==true ? $"实时听音：{client.Profile.Title}" : "实时听音：静音";
    public bool ConfigurationEnabled => !connected && !busy && !testing && !closed&&!motionBusy&&!jogBusy&&!motionClosing&&!LifecycleBusy;
    public bool CaptureSettingsEnabled => !testing && !busy && !closed&&!motionBusy&&!jogBusy&&!motionClosing&&!LifecycleBusy;
    private bool CaptureMatchesFixture=>!EmptyFixtureTest&&(activeFixture is null||(!activeFixture.IsEmptyFixtureTest&&activeFixture.Station==client?.Profile.Station));
    public bool CanListen => connected && client?.ListeningWindowOpen==true && !closed && !previewPaused && !stopping;
    public AsyncCommand ConnectCommand { get; }
    public AsyncCommand DisconnectCommand { get; }
    public AsyncCommand CaptureCommand { get; }
    public AsyncCommand AlternatingCommand { get; }
    public DelegateCommand StopCommand { get; }
    public DelegateCommand HomeCommand { get; }
    public DelegateCommand SettingsCommand { get; }
    public DelegateCommand SaveSettingsCommand { get; }
    public DelegateCommand ExpandLogsCommand { get; }
    public DelegateCommand OpenLogsCommand { get; }
    public MainWindowViewModel(string? settingsPath = null, Func<WorkflowProfile, BenchSettings, IBenchClient>? factory = null,Func<MotionSettings,IMotionController>? motionFactory=null,ISvmInference? svm=null)
    {
        store = new(settingsPath ?? BenchSettingsStore.DefaultPath);
        this.factory = factory ?? CreateBenchClient;
        BenchSettings value;
        try { value = store.Load(); } catch (Exception ex) { value = new(); LogError("参数文件无法使用，原文件保留：" + ex); }
        SelectedStation = value.Station; RepeatCount = value.RepeatCount; AutoRounds=value.AutoRounds; IntervalSeconds = value.IntervalSeconds;
        LateThresholdMs = value.LateThresholdMs; StorageRoot = value.StorageRoot; Volume = value.Volume * 100; TestLabel = value.TestLabel;
        ListeningGain=value.ListeningGain;
        StabilityTimeoutSeconds=value.StabilityTimeoutSeconds;
        ForwardWaitSeconds=value.ForwardWaitSeconds;ReverseWaitSeconds=value.ReverseWaitSeconds;
        InitializeLabels(value);
        InitializeSvmSettings(value.Svm);
        InitializeDetectionSettings(value.Detection);
        InitializeMotion(value.Motion,motionFactory);
        try { fileLog = new SessionFileLog(Path.Combine(value.StorageRoot,"logs")); }
        catch (Exception ex)
        {
            LogError("指定目录创建日志失败："+ex);
            try { fileLog=new SessionFileLog(Path.Combine(Path.GetDirectoryName(storePath(settingsPath))!,"logs")); }
            catch(Exception fallback) { LogError("备用日志目录创建失败："+fallback); }
        }
        while(earlyFileLogs.TryDequeue(out var pending)) {if(pending.IsError)fileLog?.WriteError(pending.Line);else fileLog?.Write(pending.Line);}
        InitializeAnalysis(svm);
        ConnectCommand = new(ConnectAsync, Error, () => ConfigurationEnabled);
        DisconnectCommand = new(DisconnectAsync, Error, () => connected && !busy && !closed && !automatic && !LifecycleBusy);
        CaptureCommand = new(RunCapturesAsync, Error, () => connected && client?.IsReady == true && !busy && !testing && !closed&&!motionBusy&&!jogBusy&&!motionClosing&&!LifecycleBusy&&CaptureMatchesFixture);
        AlternatingCommand = new(RunAlternatingAsync, Error, () => CanStartCollection&&(!MotionEnabled||(MotionConnected&&AllowRealOutputs)));
        StopCommand = new(RequestStop, () => (connected||busy||LifecycleBusy||testing||motionBusy||jogBusy||activeFixture is not null) && !stopping && !closed);
        InitializeStartupCommands();
        HomeCommand = new(() => {SettingsVisible = false;MotionPageVisible=false;LogsExpanded=false;});
        ExpandLogsCommand = new(() => { if(SettingsVisible)LogsExpanded=!LogsExpanded; });
        OpenLogsCommand = new(() => { try { Process.Start(new ProcessStartInfo(Path.GetDirectoryName(LogFilePath)!) {UseShellExecute=true}); } catch(Exception ex) { Error(ex); } });
        SettingsCommand = new(() => {MotionPageVisible=false;LogsExpanded=false; SettingsVisible = true;});
        SaveSettingsCommand = new(() =>
        {
            try { store.Save(SnapshotSettings()); Status = "参数已保存"; Log(Status); }
            catch (Exception ex) { Error(ex); }
        }, () => CaptureSettingsEnabled);
        RefreshPanels();
        Log("运行日志文件："+LogFilePath);
        Log("换件检测已关闭；同一电机可重复测试，仍检查电机在位及机构限位。");
        Log("启动仅连接接口；开始后执行机构及内部判稳，通过后才正式保存、绘图和听音，按A/B交替循环。");
    }
    private static IBenchClient CreateBenchClient(WorkflowProfile profile, BenchSettings settings)
    {
        string project = Path.Combine(AppContext.BaseDirectory, "AlgocadeProject");
        var selected = DetectionPipelineConfiguration.Resolve(project, WorkflowProfile.CurrentDetectionExport(profile.Station));
        if(selected.BoxOutput is {} output) selected = selected with { BoxOutput = output with { Rules = settings.Detection.ToRules() } };
        return new BenchClient(project, settings.StorageRoot, selected, settings.LateThresholdMs,
            nativeArchiveRoot: Path.Combine(settings.StorageRoot, "采集", ".Algocade暂存"));
    }
    private static string storePath(string? path)=>path??BenchSettingsStore.DefaultPath;
    private BenchSettings SnapshotSettings() => new() { Station = SelectedStation, RepeatCount = RepeatCount, AutoRounds=AutoRounds,
        IntervalSeconds = IntervalSeconds, LateThresholdMs = LateThresholdMs, StorageRoot = StorageRoot, TestLabel = TestLabel, Volume = Volume / 100,ListeningGain=ListeningGain,StabilityTimeoutSeconds=StabilityTimeoutSeconds,ForwardWaitSeconds=ForwardWaitSeconds,ReverseWaitSeconds=ReverseWaitSeconds,Motion=MotionSettingsSnapshot(),Labels=SnapshotLabels(),LabelHistory=SnapshotLabelHistory(),Svm=SnapshotSvmSettings(),Detection=SnapshotDetectionSettings() };
    private void RefreshCommands()
    {
        foreach(var catalog in LabelCatalogs)catalog.Refresh();
        ConnectCommand.Refresh(); DisconnectCommand.Refresh(); CaptureCommand.Refresh(); AlternatingCommand.Refresh(); StopCommand.Refresh(); SaveSettingsCommand.Refresh();
        StartCollectionCommand?.Refresh(); ReconnectDevicesCommand?.Refresh();
        Changed(nameof(ConfigurationEnabled)); Changed(nameof(CaptureSettingsEnabled)); Changed(nameof(CanListen));
        RefreshMotionCommands();
    }
    public Task ConnectAsync()=>ConnectAcquisitionAsync(true);
    private Task ConnectIdleAsync()=>ConnectAcquisitionAsync(false);
    private Task ConnectAcquisitionAsync(bool startData)
    {
        if (busy || connected || closed||testing||motionBusy||jogBusy||motionClosing) return Task.CompletedTask;
        return connectionTask = ConnectCoreAsync(startData);
    }
    private async Task ConnectCoreAsync(bool startData)
    {
        var settings = SnapshotSettings(); settings.Validate(); store.Save(settings);
        busy = true; previewPaused = !startData; preparation?.Dispose(); preparation = new(); RefreshCommands(); Status = startData?"正在启动所选工位采集…":"正在连接采集接口…";
        IBenchClient? value = null;
        try
        {
            value = factory(WorkflowProfile.For(SelectedStation == 0 ? StationId.A : StationId.B), settings);
            client = value; value.Message += Log;
            Stage(value.Profile.Station,StationRunStage.Connecting);
            if(startData)await value.ConnectAsync(preparation.Token);else await value.ConnectIdleAsync(preparation.Token);
            connected = true; Completed = 0; ReceptionLate = 0; finalSnapshot = null;
            DiagnosticDirectory = value.DiagnosticDirectory;
            Station(value.Profile.Station).StartSession();
            if(startData)value.Listen(EffectiveListening, Volume / 100,ListeningGain);
            Stage(value.Profile.Station,startData?StationRunStage.Preparing:StationRunStage.Ready);
            Status = value.Profile.Title + (startData?"采集已启动":"接口已连接，等待开始采集");
            if(DiagnosticDirectory.Length>0)Log("诊断目录：" + DiagnosticDirectory);
        }
        catch (Exception original)
        {
            if(value is not null)Stage(value.Profile.Station,StationRunStage.Fault);
            if (value is not null)
            {
                try { await value.DisposeAsync(); } catch (Exception cleanup) { LogError("连接清理异常：" + cleanup); }
                value.Message -= Log;
            }
            client = null; throw new IOException("连接失败：" + original.GetBaseException().Message, original);
        }
        finally { busy = false; RefreshPanels(); RefreshCommands(); }
    }
    public Task RunCapturesAsync()
    {
        if (testing || busy || closed || motionBusy || jogBusy || motionClosing || LifecycleBusy || !connected || client?.IsReady != true) return Task.CompletedTask;
        if(!CaptureMatchesFixture){Status=EmptyFixtureTest||activeFixture?.IsEmptyFixtureTest==true?"空载机构调试不执行采集，请先回原并取消空载模式。":"机构工位与当前采集工位不同，请先回原并连接对应工位采集。";return Task.CompletedTask;}
        return testTask = CaptureCoreAsync();
    }
    private async Task CaptureCoreAsync()
    {
        var settings = SnapshotSettings(); settings.Validate(); store.Save(settings);
        var value = client!; int count = settings.RepeatCount;
        value.ConfigureDetection(settings.Detection.ToRules());
        var dataDirection = SelectedDirection == 0 ? MotorDirection.Forward : MotorDirection.Reverse;
        var target = Station(value.Profile.Station);
        testing = true; repetitions = new(); RefreshCommands();
        Action<MotorDirection> onStarted=part=>Stage(value.Profile.Station,part==MotorDirection.Forward?StationRunStage.ForwardCapturing:StationRunStage.ReverseCapturing);
        Action onWaveEnd=()=>Stage(value.Profile.Station,dataDirection==MotorDirection.Forward?StationRunStage.ForwardAnalyzing:StationRunStage.ReverseAnalyzing);
        value.CaptureStarted+=onStarted;value.WaveformCompleted+=onWaveEnd;
        try
        {
            for (int i = 1; i <= count && !repetitions.IsCancellationRequested; i++)
            {
                string serial = settings.Labels.Stem(DateTime.Now);
                Status = $"{value.Profile.Title} · 第{i}/{count}次，采集及工程推理中";
                target.BeginCapture(dataDirection, serial);
                // Stop repetitions never truncates an already accepted Scope; window close owns bounded Run shutdown.
                var result = await WithFixtureGuardAsync(value.CaptureAsync(serial, dataDirection, repetitions.Token),activeFixture);
                Completed++;
                if (value.LastTiming is { } timing)
                {
                    if (timing.ReceptionLate) ReceptionLate++;
                    LastTimingText = $"点数 {result.Samples} / {result.SampleRate:0}Hz · 触发至波形结束 {timing.TriggerToWaveformMs:F0}ms · 波形接收 {timing.WaveformWallMs:F0}ms · 偏差 {timing.WaveformExcessMs:+0;-0;0}ms · 全部结果及落盘 {timing.CompleteAndFlushMs:F0}ms";
                }
                target.Complete(result, value.LastTiming, dataDirection); target.EndCapture(); NotifySelectedImages();
                Log("采集已保存：" + result.Directory + "；工程返回布尔值=" + result.Passed);
                if (i < count && settings.IntervalSeconds > 0 && !repetitions.IsCancellationRequested)
                { try { await Task.Delay(TimeSpan.FromSeconds(settings.IntervalSeconds), repetitions.Token); } catch (OperationCanceledException) { break; } }
            }
            Status = "本轮测试结束";Stage(value.Profile.Station,StationRunStage.Complete);
        }
        catch (OperationCanceledException) when (repetitions?.IsCancellationRequested == true)
        { target.Fail(dataDirection, "未发送新的采集", true); Status = "重复已停止，未发送新的采集"; }
        catch (Exception ex) { target.Fail(dataDirection, ex.GetBaseException().Message, false); throw; }
        finally
        {
            value.CaptureStarted-=onStarted;value.WaveformCompleted-=onWaveEnd;
            target.EndCapture(); testing = false; repetitions?.Dispose(); repetitions = null;
            if(activeFixture is not null&&(manualMotionStop?.IsCancellationRequested==true||activeFixture.Failure.IsCompletedSuccessfully))await ReleaseStoppedManualFixtureAsync();
            RefreshPanels(); RefreshCommands();
        }
    }
    public async Task DisconnectAsync()
    {
        if (busy || client is null) return;
        busy = true; repetitions?.Cancel(); RefreshCommands();
        var value = client; value.Listen(false, Volume / 100);
        try { await value.DisposeAsync(); if (testTask is not null) { try { await testTask; } catch (Exception ex) { LogTaskException("采集收尾",ex); } } Status = "已断开；诊断文件已收尾"; }
        finally
        {
            finalSnapshot = value.Diagnostics.Snapshot(); value.Message -= Log;
            if (value.Error is not null) LogError(value.Error);
            client = null; connected = false; busy = false; RefreshPanels(); RefreshCommands();
        }
    }
    public Task RunAlternatingAsync()
    {
        if (testing || busy || closed || motionBusy || jogBusy || motionClosing || LifecycleBusy) return Task.CompletedTask;
        if(EmptyFixtureTest)throw new InvalidOperationException("空载机构调试仅用于手动进位/回原；请先回原并取消空载模式，再开始自动测试。");
        if(activeFixture is not null)throw new InvalidOperationException("请先将手动进位的工位复位，再启动自动流程。");
        return testTask=AlternatingCoreAsync();
    }
    private async Task ReleaseAutomaticClientAsync()
    {
        var value=client;if(value is null)return;
        value.Listen(false,0);
        try { await value.DisposeAsync(); }
        finally { finalSnapshot=value.Diagnostics.Snapshot();value.Message-=Log;if(ReferenceEquals(client,value))client=null;connected=false;RefreshPanels(); }
    }
    private async Task AlternatingCoreAsync()
    {
        var settings=SnapshotSettings();settings.Validate();store.Save(settings);
        if(AutoRounds is <0 or >10000)throw new ArgumentException("循环轮数应为0–10000，0表示持续到停止。");
        int limit=AutoRounds;
        automatic=testing=true;previewPaused=false;repetitions=new();RefreshCommands();
        AlternatingBenchReport? report=null;Completed=ReceptionLate=0;
        try
        {
            if(settings.Motion.Enabled)await ValidateMotionStartAsync(settings.Motion);
            report=new AlternatingBenchReport(settings.StorageRoot,settings);AutomaticDirectory=report.DirectoryPath;
            Log($"开始 A→B 循环；机构联动={settings.Motion.Enabled}；工作位后等待{settings.Motion.FixtureSettleSeconds:G}秒、正转前等待{settings.ForwardWaitSeconds:G}秒、判稳、正转3秒、反转前等待{settings.ReverseWaitSeconds:G}秒、反转3秒；每次工位切换等待{settings.IntervalSeconds:G}秒；报告："+AutomaticDirectory);
            for(int round=1;(limit==0||round<=limit)&&!repetitions.IsCancellationRequested;round++)
            {
                var wall=Stopwatch.StartNew();var started=DateTimeOffset.Now;StationBenchTiming? left=null,right=null;Exception? failure=null;bool cancelled=false;
                try
                {
                    left=await AutomaticStationAsync(round,StationId.A,settings,repetitions.Token);await report.StationAsync(left);
                    repetitions.Token.ThrowIfCancellationRequested();
                    await WaitForStationSwitchAsync(StationId.A,StationId.B,settings.IntervalSeconds,repetitions.Token);
                    right=await AutomaticStationAsync(round,StationId.B,settings,repetitions.Token);await report.StationAsync(right);
                }
                catch(Exception ex)
                {
                    if(ex is StationVisitException visit)
                    { if(visit.Record.Station==StationId.A)left=visit.Record;else right=visit.Record;await report.StationAsync(visit.Record); }
                    failure=ex;cancelled=repetitions.IsCancellationRequested;if(cancelled)Log("循环已停止："+ex.Message);else LogError("循环中断："+ex);
                }
                bool complete=left?.Complete==true&&right?.Complete==true;
                var pair=new BenchRoundTiming(round,started,wall.Elapsed.TotalMilliseconds,left,right,complete,cancelled,failure?.ToString());
                await report.RoundAsync(pair);
                Log($"A+B 第{round}轮：完整={complete}；总耗时={pair.TotalMs:F1}ms（含连接/切换/收尾）");
                if(failure is not null) { if(!cancelled)throw new IOException("自动循环已停止；详细异常见日志。",failure);break; }
                if(limit==0||round<limit)
                {try {await WaitForStationSwitchAsync(StationId.B,StationId.A,settings.IntervalSeconds,repetitions.Token);}catch(OperationCanceledException) when(repetitions.IsCancellationRequested){break;}}
            }
            Status="A→B 循环已结束；报告："+AutomaticDirectory;
        }
        finally
        {
            try { await ReleaseAutomaticClientAsync(); }
            finally
            {
                try {if(report is not null)await report.FinishAsync();}
                finally {automatic=testing=false;repetitions?.Dispose();repetitions=null;RefreshCommands();RefreshPanels();}
            }
        }
    }
    private async Task<StationBenchTiming> AutomaticStationAsync(int round,StationId which,BenchSettings settings,CancellationToken ct)
    {
        var total=Stopwatch.StartNew();double connectMs=0;Exception? failure=null;IBenchClient? value=null;List<CaptureTiming> segments=[];List<CaptureResult> captures=[];
        FixtureVisit? fixture=null;double fixtureOffset=0;string stabilityAtCapture="未记录";
        StationReportContext? reportContext=null;
        var target=Station(which);bool captured=false;
        target.BeginCycle($"循环{round:00000}_{which}_{Guid.NewGuid():N}");
        target.StartSession();Stage(which,StationRunStage.Connecting);
        var dataDirection=MotorDirection.Forward;
        station=which==StationId.A?0:1;Changed(nameof(SelectedStation));
        Status=$"第{round}轮 · 自动连接{WorkflowProfile.For(which).Title}";
        try
        {
            ct.ThrowIfCancellationRequested();
            if(client?.IsConnected==true&&client.Profile.Station==which)value=client;
            else
            {
                await ReleaseAutomaticClientAsync();ct.ThrowIfCancellationRequested();
                value=factory(WorkflowProfile.For(which),settings);client=value;value.Message+=Log;
            }
            value.ConfigureDetection(settings.Detection.ToRules());
            if(!value.IsReady)await value.ConnectAsync(ct);
            connectMs=total.Elapsed.TotalMilliseconds;connected=true;DiagnosticDirectory=value.DiagnosticDirectory;
            value.Listen(EffectiveListening,Volume/100,ListeningGain);RefreshPanels();
            if(settings.Motion.Enabled)
            {
                EnsureMotionReady();fixtureOffset=total.Elapsed.TotalMilliseconds;
                motionStation=which==StationId.A?0:1;Changed(nameof(SelectedMotionStation));Changed(nameof(EnterFixtureText));Changed(nameof(HomeFixtureText));
                fixture=new FixtureVisit(motionCard!,which,settings.Motion,replacements,MotionLog,progress:part=>FixtureStage(which,part));activeFixture=fixture;
                Stage(which,StationRunStage.WaitingMotor);
                Status=$"第{round}轮 · {which}等待在位并横移、夹紧、顶针进位";await fixture.EnterAsync(ct);
                if(settings.Motion.FixtureSettleSeconds>0){Stage(which,StationRunStage.Settling);await WithFixtureGuardAsync(Task.Delay(TimeSpan.FromSeconds(settings.Motion.FixtureSettleSeconds),ct),fixture);}
            }
            if(settings.ForwardWaitSeconds>0)
            {
                Stage(which,StationRunStage.ForwardWaiting);Status=$"{which}正转采集前等待{settings.ForwardWaitSeconds:0.###}秒";Log(Status);
                await WithFixtureGuardAsync(Task.Delay(TimeSpan.FromSeconds(settings.ForwardWaitSeconds),ct),fixture);
            }
            await WaitForSensorStableAsync(value,fixture,settings.StabilityTimeoutSeconds,ct);
            stabilityAtCapture=value.StabilityStatus;
            var captureStarted=DateTimeOffset.Now;
            value.ArchiveDate=DateOnly.FromDateTime(captureStarted.DateTime);
            string captureSerial=settings.Labels.Stem(captureStarted.DateTime);
            reportContext=new(settings.StorageRoot,captureStarted,settings.Labels,captureSerial);
            foreach(var part in new[]{MotorDirection.Forward,MotorDirection.Reverse})
            {
                dataDirection=part;ct.ThrowIfCancellationRequested();
                if(part==MotorDirection.Reverse)
                {
                    Stage(which,StationRunStage.Changeover);
                    var forward=segments[0];double deadline=forward.TriggerTimestampSeconds+forward.TriggerToWaveformMs/1000+settings.ReverseWaitSeconds;
                    double remaining=deadline-(double)Stopwatch.GetTimestamp()/Stopwatch.Frequency;
                    if(remaining>0){Status=$"第{round}轮 · {value.Profile.Title}反转采集前等待";await WithFixtureGuardAsync(Task.Delay(TimeSpan.FromSeconds(remaining),ct),fixture);}
                    else if(-remaining*1000>settings.LateThresholdMs)Log($"{which} 正转结果/保存超出{settings.ReverseWaitSeconds:0.###}秒换向等待 {-remaining*1000:F1}ms");
                }
                string serial=captureSerial;
                target.BeginCapture(part,serial);Status=$"第{round}轮 · {value.Profile.Title} · {part}采集及分析中";
                Action<MotorDirection> onStarted=direction=>Stage(which,direction==MotorDirection.Forward?StationRunStage.ForwardCapturing:StationRunStage.ReverseCapturing);
                Action onWaveEnd=()=>
                {
                    Stage(which,ct.IsCancellationRequested?StationRunStage.Stopping:part==MotorDirection.Forward?StationRunStage.ForwardAnalyzing:fixture is null?StationRunStage.ReverseAnalyzing:StationRunStage.AnalyzingAndReturning);
                    if(fixture is not null&&(part==MotorDirection.Reverse||ct.IsCancellationRequested))_=fixture.BeginReturnHome();
                };
                value.CaptureStarted+=onStarted;
                value.WaveformCompleted+=onWaveEnd;
                CaptureResult result;
                try {result=await WithFixtureGuardAsync(value.CaptureAsync(serial,part,ct),fixture);}
                finally {value.WaveformCompleted-=onWaveEnd;value.CaptureStarted-=onStarted;}
                var timing=value.LastTiming??throw new IOException("采集缺少时序记录。");segments.Add(timing);Completed++;
                if(timing.ReceptionLate)ReceptionLate++;
                target.Complete(result,timing,part);target.EndCapture();NotifySelectedImages();
                captures.Add(result);
                LastTimingText=$"{which} {part} 采集 {timing.TriggerToWaveformMs:F0}ms · 分析完成 {timing.AnalysisCompleteMs:F0}ms · 落盘 {timing.CompleteAndFlushMs:F0}ms";
                Log(LastTimingText+"；数据："+result.Directory);
            }
            captured=true;
            QueueAnalysis(target,captures,reportContext,settings.Svm.ForStation(which));
        }
        catch(Exception ex)
        {
            failure=ex;target.FailCycle();target.Fail(dataDirection,ex.GetBaseException().Message,ct.IsCancellationRequested);
            if(reportContext is not null&&captures.Count<2)dailyReport.RecordIncomplete(target.AnalysisId,which,reportContext,captures,ex.ToString());
        }
        finally
        {
            target.EndCapture();
            if(fixture is not null)
            {
                try {await fixture.DisposeAsync();fixture.ThrowIfFailed();}
                catch(Exception cleanup){failure=failure is null?cleanup:new AggregateException(failure,cleanup);}
                finally {if(ReferenceEquals(activeFixture,fixture))activeFixture=null;}
            }
            try {await ReleaseAutomaticClientAsync();}catch(Exception cleanup){failure=failure is null?cleanup:new AggregateException(failure,cleanup);}
            if(failure is not null)target.FailCycle();
            Stage(which,failure is null?StationRunStage.Complete:ct.IsCancellationRequested?StationRunStage.Stopped:StationRunStage.Fault);
        }
        var metrics=value?.Diagnostics.Snapshot()??new BenchDiagnostics().Snapshot();
        var first=segments.FirstOrDefault();var last=segments.LastOrDefault();double offset=first is null||last is null?0:(last.TriggerTimestampSeconds-first.TriggerTimestampSeconds)*1000;
        var record=new StationBenchTiming(round,which,connectMs,total.Elapsed.TotalMilliseconds,segments,metrics,value?.DiagnosticDirectory??"",captured&&failure is null,failure?.ToString())
        {
            AcquisitionMs=captured?offset+last!.TriggerToWaveformMs:null,
            AnalysisCompleteMs=captured?offset+last!.AnalysisCompleteMs:null,
            CompleteAndFlushMs=captured?offset+last!.CompleteAndFlushMs:null,
            ChangeoverMs=captured?offset-first!.TriggerToWaveformMs:null
            ,MotionEnabled=settings.Motion.Enabled,MotionStartedMs=fixtureOffset+fixture?.MotionStartedMs,WorkConfirmedMs=fixtureOffset+fixture?.WorkConfirmedMs,
            HomeConfirmedMs=fixtureOffset+fixture?.HomeConfirmedMs,StabilityAtCapture=stabilityAtCapture
        };
        // Persist even a failed visit so its timing/counters are not lost when no B visit can run.
        if(failure is not null)throw new StationVisitException(record,failure);
        return record;
    }
    private sealed class StationVisitException(StationBenchTiming record,Exception inner):Exception(inner.Message,inner) { public StationBenchTiming Record { get; }=record; }
    public void Error(Exception ex) { Status = "异常：" + ex.GetBaseException().Message; LogError(ex.ToString()); }
    private void Log(string text) => LogCore(text,text.StartsWith("Runtime stderr:",StringComparison.Ordinal)||text.StartsWith("采集会话异常：",StringComparison.Ordinal)||text.StartsWith("运行终态 Failed",StringComparison.Ordinal)||text.StartsWith("运行终态 Aborted",StringComparison.Ordinal));
    private void LogError(string text) => LogCore(text,true);
    private void LogTaskException(string context,Exception ex)
    { if(ex is OperationCanceledException)Log(context+"已取消。");else LogError(context+"异常："+ex); }
    private void LogCore(string text,bool isError)
    {
        string line=$"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{(isError?"ERROR":"INFO")}] {text}";
        if(fileLog is null)earlyFileLogs.Enqueue((line,isError));else if(isError)fileLog.WriteError(line);else fileLog.Write(line);
        pendingLogs.Enqueue(line);
        while (pendingLogs.Count > 300) pendingLogs.TryDequeue(out _);
    }
    private void NotifySelectedImages() { Changed(nameof(OriginalImage)); Changed(nameof(OverlayImage)); }
    private void RefreshPanels()
    {
        foreach (var panel in new[] { A, B })
        {
            bool active = client?.Profile.Station == panel.Station;
            bool selected = (SelectedStation == 0 ? StationId.A : StationId.B) == panel.Station;
            panel.SetRunStage(stages.TryGetValue(panel.Station,out var runStage)?runStage:active&&client?.IsConnected==true?StationRunStage.Ready:StationRunStage.Idle);
            var live=active&&!previewPaused?client!.Preview():null;
            panel.Refresh(selected, active && client?.IsReady == true,
                active ? CardStatus : selected ? "已选择，等待连接" : "待机 · 保留最近采集结果",
                active && connected && client?.IsListening == true,
                live?.Samples, live?.DurationSeconds);
        }
        Changed(nameof(Connection)); Changed(nameof(Listening));
    }
    public void Refresh()
    {
        RefreshAnalysis();
        Changed(nameof(LogStatus));
        RefreshMotion();
        while (pendingLogs.TryDequeue(out string? text)) { Logs.Add(text); if (Logs.Count > 300) Logs.RemoveAt(0); }
        var value = client;
        var m = value?.Diagnostics.Snapshot() ?? finalSnapshot;
        var visible=!previewPaused?value?.Preview():null;double visiblePeak=visible?.Samples.Select(x=>Math.Abs(x)).DefaultIfEmpty().Max()??0;
        CardStatus = value?.IsReady != true ? value?.IsConnected==true?"未启动 · 等待开始采集":"未连接 / 运行已结束" : value.LastContinuous is not { } last ? "已就绪，等待真实数据"
            : DateTimeOffset.UtcNow - last > TimeSpan.FromSeconds(2) ? "连续数据超时" : value.Profile.Title+(value.LiveSignal is {} signal?$" · {signal.Channel} · "+(visible?.Samples.Length>0?$"峰值{visiblePeak:G3}g":"内部监测中"):" 内部监测中");
        AudioStatus = !connected || value?.IsListening!=true ? "静音" : value.Error is { } error ? "异常：" + error
            : m?.AudioReads > 0 ? "试听中 · Windows默认输出" : "等待播放回调";
        if (visible is not null) Waveform = visible.Samples;
        RefreshPanels();
        RefreshCommands();
    }
    public ValueTask DisposeAsync() => new(disposal ??= CloseAsync());
    private async Task CloseAsync()
    {
        closed = true; previewPaused=true;client?.Listen(false,0);
        try {if(motionCard is Jiehe.Algocade.Core.Motion.IShutdownMotionController shutdown)await Task.Run(shutdown.BeginShutdown);}
        catch(Exception ex){LogError("退出前封锁机构进位失败："+ex);}
        devicesStop?.Cancel();startCollectionStop?.Cancel();preparation?.Cancel(); repetitions?.Cancel(); manualMotionStop?.Cancel();
        if(motionCard is not Jiehe.Algocade.Core.Motion.IShutdownMotionController)
            try {await EndOutputJogAsync();}catch(Exception ex){LogError("关闭时手动输出关闭失败："+ex);}
        if(devicesTask is {IsCompleted:false})try{await devicesTask;}catch(Exception ex){LogTaskException("关闭设备",ex);}
        if (connectionTask is { IsCompleted: false }) { try { await connectionTask; } catch (Exception ex) { LogTaskException("关闭连接",ex); } }
        try { if (client is not null) { var value = client; await value.DisposeAsync(); finalSnapshot = value.Diagnostics.Snapshot(); value.Message -= Log; } }
        finally
        {
            if (testTask is not null) { try { await testTask; } catch (Exception ex) { LogTaskException("关闭测试",ex); } }
            if(startCollectionTask is {IsCompleted:false})try{await startCollectionTask;}catch(Exception ex){LogTaskException("关闭采集",ex);}
            if(stopCollectionTask is {IsCompleted:false})try{await stopCollectionTask;}catch(Exception ex){LogTaskException("关闭采集收尾",ex);}
            connected = false; A.Dispose(); B.Dispose(); preparation?.Dispose(); repetitions?.Dispose();devicesStop?.Dispose();startCollectionStop?.Dispose();
            try {await CloseMotionAsync();}
            finally {try{await analyses.DisposeAsync();}finally{try{await dailyReport.DisposeAsync();}finally{if(fileLog is not null)await fileLog.DisposeAsync();}}}
        }
    }
}
