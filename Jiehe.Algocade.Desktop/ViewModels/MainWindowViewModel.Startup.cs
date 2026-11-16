namespace Jiehe.Algocade.Desktop.ViewModels;

public sealed partial class MainWindowViewModel
{
    private Task? startupTask, devicesTask, startCollectionTask, stopCollectionTask;
    private CancellationTokenSource? devicesStop, startCollectionStop;
    private bool devicesConnecting, startingCollection, stopping, previewPaused;
    private bool captureOnlyValidation;
    public bool CaptureOnlyValidation
    {
        get => captureOnlyValidation;
        set
        {
            if (!CaptureSettingsEnabled || !Set(ref captureOnlyValidation, value)) return;
            RefreshCommands();
        }
    }
    private bool LifecycleBusy => devicesConnecting || startingCollection || stopping;
    private bool EffectiveListening => ListeningEnabled && !previewPaused && !closed;
    private bool CanStartCollection => !closed && !LifecycleBusy && !busy && !testing && !motionBusy && !jogBusy &&
        !motionClosing && !EmptyFixtureTest && activeFixture is null;
    public AsyncCommand StartCollectionCommand { get; private set; } = null!;
    public AsyncCommand ReconnectDevicesCommand { get; private set; } = null!;
    public Task Initialization => startupTask ?? Task.CompletedTask;
    public Task StopCompletion => stopCollectionTask ?? Task.CompletedTask;

    private void InitializeStartupCommands()
    {
        StartCollectionCommand = new(StartCollectionAsync, Error, () => CanStartCollection);
        ReconnectDevicesCommand = new(ConnectDevicesAsync, Error, () => !closed && !LifecycleBusy && !busy && !testing &&
            !motionBusy && !jogBusy && !motionClosing && activeFixture is null);
    }

    // The production window calls this once; construction itself has no hardware side effects.
    public Task InitializeAsync() => startupTask ??= ConnectDevicesAsync();

    public Task ConnectDevicesAsync()
    {
        if (devicesTask is { IsCompleted: false }) return devicesTask;
        if (closed || stopping || busy || testing || motionBusy || jogBusy || motionClosing || activeFixture is not null)
            return Task.CompletedTask;
        return devicesTask = ConnectDevicesCoreAsync();
    }

    private async Task ConnectDevicesCoreAsync()
    {
        devicesConnecting = true;
        devicesStop?.Dispose(); devicesStop = new();
        var ct = devicesStop.Token;
        var failures = new List<string>();
        RefreshCommands();
        Log("自动连接开始：仅连接A工位Algocade接口及运动卡，不订阅通道、不启动采集或听音。");
        try
        {
            if (client?.IsConnected != true)
            {
                try
                {
                    if (client is not null) await ReleaseAutomaticClientAsync();
                    ct.ThrowIfCancellationRequested();
                    station = 0; Changed(nameof(SelectedStation));
                    await ConnectIdleAsync();
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                { failures.Add("采集卡：" + ex.GetBaseException().Message); LogError("采集自动连接失败：" + ex); }
            }
            ct.ThrowIfCancellationRequested();
            if (!CaptureOnlyValidation && !MotionConnected)
            {
                try { await ConnectMotionAsync(); }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                { failures.Add("运动卡：" + ex.GetBaseException().Message); LogError("运动卡自动连接失败：" + ex); }
            }
            ct.ThrowIfCancellationRequested();
            Status = failures.Count == 0 ? "设备接口已连接，等待开始采集" : "自动连接未完成：" + string.Join("；", failures);
            if(failures.Count==0)Log(Status);else LogError(Status);
        }
        catch (Exception) when (ct.IsCancellationRequested || closed)
        { Log("自动连接已停止。"); }
        finally { devicesConnecting = false; RefreshPanels(); RefreshCommands(); }
    }

    public Task StartCollectionAsync()
    {
        if (!CanStartCollection) return Task.CompletedTask;
        return startCollectionTask = StartCollectionCoreAsync();
    }

    private async Task StartCollectionCoreAsync()
    {
        startingCollection = true;
        startCollectionStop?.Dispose(); startCollectionStop = new();
        var ct = startCollectionStop.Token;
        RefreshCommands();
        try
        {
            // Only the explicit session setting can bypass fixture motion.
            MotionEnabled = !CaptureOnlyValidation;
            await ConnectDevicesAsync();
            ct.ThrowIfCancellationRequested();
            if (closed) return;
            if (client?.IsConnected != true) throw new IOException("采集接口连接未就绪，请查看运行日志并重试。");
            if (!CaptureOnlyValidation && !MotionConnected) throw new IOException("运动控制卡连接未就绪，不能开始完整测试流程，请查看运行日志并重试。");
            // Startup only reads IO; an explicit Start authorizes the complete automatic sequence.
            AllowRealOutputs = !CaptureOnlyValidation;
            Log(CaptureOnlyValidation
                ? "开始仅采集验证：A工位等待及判稳→正转3秒→反转前等待→反转3秒→原生归档切分→B工位同样执行。"
                : "开始完整测试：A工位横移、夹紧、顶针进位→工作位后等待→正转前等待→传感器判稳→正转采集→反转前等待及采集→回原及收尾→工位切换等待→B工位同样执行，交替循环。");
            previewPaused = false;
            startingCollection = false;
            await RunAlternatingAsync();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally { startingCollection = false; RefreshPanels(); RefreshCommands(); }
    }

    private void StopLiveAcquisition()
    {
        previewPaused = true;
        client?.Listen(false, 0, ListeningGain);
        preparation?.Cancel(); devicesStop?.Cancel(); startCollectionStop?.Cancel();
        Changed(nameof(Listening)); Changed(nameof(CanListen));
        Log("停止请求：听音已关闭、实时波形已冻结；不再触发新分段，已触发分段完整收尾。");
        if (stopCollectionTask is not { IsCompleted: false }) stopCollectionTask = StopCollectionCoreAsync();
    }

    private async Task StopCollectionCoreAsync()
    {
        var stoppedStation=client?.Profile.Station;
        stopping = true; RefreshCommands();
        try
        {
            foreach (var task in new[] { devicesTask, connectionTask, startCollectionTask, testTask }.Where(t => t is not null).Distinct())
            {
                try { await task!; }
                catch (Exception ex) { LogTaskException("停止收尾",ex); }
            }
            await ReleaseAutomaticClientAsync();
            if(stoppedStation is {} which&&(!stages.TryGetValue(which,out var stage)||stage!=StationRunStage.Fault))Stage(which,StationRunStage.Stopped);
            Status = "采集和听音已停止" + (motionBusy || activeFixture is not null ? "，机构正在顺序回原" : "");
            Log(Status);
        }
        catch (Exception ex) { Error(ex); }
        finally { stopping = false; RefreshPanels(); RefreshCommands(); }
    }
}
