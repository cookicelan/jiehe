using Jiehe.Algocade.Core;
using System.Threading.Channels;
using Jiehe.Algocade.Infrastructure.Compatibility;
using System.Collections.Concurrent;
using Algocade.Workflow.Protocol;

namespace Jiehe.Algocade.Infrastructure.Algocade;

public sealed class WorkflowSession(IRuntimeTransport transport, Action<DataUpdate>? realtime = null, WorkflowProfile? profile = null,
    Func<string, string, MotorDirection, string, WorkflowProfile?, IClientCaptureArchive>? archiveFactory = null,
    long archiveBufferBytes=128L*1024*1024,int archiveBufferFrames=4096) : ICaptureSession, IAsyncDisposable
{
    private readonly WorkflowClientControl control = new();
    private readonly CancellationTokenSource readersCancellation = new();
    private readonly object gate = new();
    private readonly Channel<(DataUpdate Update,long Bytes)> data = Channel.CreateBounded<(DataUpdate,long)>(new BoundedChannelOptions(archiveBufferFrames)
        { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
    private readonly long bufferLimit=archiveBufferBytes>0?archiveBufferBytes:throw new ArgumentOutOfRangeException(nameof(archiveBufferBytes));
    private long pendingBytes;
    public long PendingArchiveBytes=>Interlocked.Read(ref pendingBytes);
    private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource connectionReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource runRequested = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<Exception> failure = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly HashSet<string> seenScopes = [];
    private readonly ConcurrentQueue<RunStatus> streamTerminals = new();
    private Task? execution, shutdown;
    private RunStatus? status;
    private IClientCaptureArchive? active;
    private string runId = "";
    private bool closing;
    private int capturing;
    public event Action<string>? Message;
    public event Action? CaptureTriggering;
    public bool IsReady => ready.Task.IsCompletedSuccessfully && !closing && execution is { IsCompleted: false };
    public bool IsConnected => connectionReady.Task.IsCompletedSuccessfully && !closing && execution is { IsCompleted: false };
    public Task Completion => execution ?? Task.CompletedTask;
    public string RunId => runId;
    public string CommittedArchivePath { get; private set; } = "";
    public Task TriggerWindowAsync(CancellationToken ct) => TriggerCoreAsync(ct);
    private async Task TriggerCoreAsync(CancellationToken ct)
    {
        if (!IsReady) throw new InvalidOperationException("采集会话未就绪。");
        await WaitTriggerAsync(WorkflowContract.StartTrigger, ct);
        await FireAsync(WorkflowContract.StartTrigger);
    }

    public Task ConnectIdleAsync()
    {
        lock(gate)
        {
            if(closing)throw new InvalidOperationException("当前会话已关闭，请新建连接。");
            execution??=Task.Run(ExecuteAsync);
            return connectionReady.Task;
        }
    }

    public Task StartAsync()
    {
        lock (gate)
        {
            if (closing) throw new InvalidOperationException("当前会话已关闭，请新建连接。");
            execution ??= Task.Run(ExecuteAsync);
            runRequested.TrySetResult();
            return ready.Task;
        }
    }

    private async Task ExecuteAsync()
    {
        List<Exception> errors = [];
        List<Task> workers = [];
        Task writer = Task.CompletedTask;
        var ct = readersCancellation.Token;
        try
        {
            if (transport is IRuntimeMessages runtimeMessages) runtimeMessages.Message += ForwardRuntimeMessage;
            Message?.Invoke("启动 Algocade 并校验接口…");
            await transport.ConnectAsync(control.PreparationToken);
            connectionReady.TrySetResult();
            Message?.Invoke("Algocade接口已连接；通道采集及监听尚未启动。");
            await runRequested.Task.WaitAsync(control.PreparationToken);
            var prepared = await transport.PrepareAsync(control.PreparationToken);
            if (prepared.State != RunState.Prepared || string.IsNullOrWhiteSpace(prepared.RunId)) throw new InvalidDataException("PrepareRun 未返回有效 PREPARED 状态。");
            runId = prepared.RunId;
            Volatile.Write(ref status, prepared);
            List<Task> subscriptionsReady = [];
            foreach (var endpoint in transport.ObservationIds)
            {
                var subscribed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                subscriptionsReady.Add(subscribed.Task);
                workers.Add(WatchAsync(ReadAsync(endpoint, subscribed, ct)));
            }
            writer = WatchAsync(WriteAsync(ct));
            await AwaitOrFailure(Task.WhenAll(subscriptionsReady).WaitAsync(TimeSpan.FromSeconds(10), control.PreparationToken));
            Message?.Invoke($"{transport.ObservationIds.Count}路事件监听已就绪，准备启动连续采集。");
            await control.StartAsync(async () =>
            {
                var started = await transport.StartAsync(runId);
                CheckStatus(started);
                Volatile.Write(ref status, started);
                if (started.State != RunState.Running) throw new IOException("Start 未返回 RUNNING 状态。");
            });
            ready.TrySetResult();
            Message?.Invoke("连续采集已启动；监听持续接收，等待逐方向3秒采集触发。");
            var polling = WatchAsync(PollAsync(ct));
            workers.Add(polling);
            await AwaitOrFailure(polling);
            await AwaitOrFailure(Task.WhenAll(workers).WaitAsync(TimeSpan.FromSeconds(15)));
            data.Writer.TryComplete();
            await AwaitOrFailure(writer);
            var terminal = Volatile.Read(ref status)!;
            await control.SealAsync();
            await transport.ReleaseAsync(runId);
            var streamErrors = streamTerminals.Where(x => x.State != terminal.State || x.Errors.Count > 0).ToArray();
            if (streamErrors.Length > 0)
                throw new IOException("订阅终态异常：" + string.Join("；", streamErrors.Select(x => $"{x.State}: {string.Join("；", x.Errors)}").Distinct()));
            if (terminal.State is RunState.Failed or RunState.Aborted || terminal.Errors.Count != 0)
                throw new IOException($"Algocade 终态 {terminal.State}：{string.Join("；", terminal.Errors)}；设备清理不能视为成功。");
        }
        catch (Exception ex)
        {
            if(ex is OperationCanceledException&&closing&&!runRequested.Task.IsCompleted)
            {
                connectionReady.TrySetCanceled();ready.TrySetCanceled();
            }
            else
            {
                errors.Add(ex);
                connectionReady.TrySetException(ex);ready.TrySetException(ex);
            }
            lock (gate) active?.Fail(ex);
        }
        finally
        {
            lock (gate) closing = true;
            try { await control.SealAsync(); } catch (Exception ex) { errors.Add(ex); }
            // Closing stdin leaves the runtime its EOF cleanup budget; reader cancellation is deliberately later.
            try { await transport.DisposeAsync(); } catch (Exception ex) { errors.Add(ex); }
            if (transport is IRuntimeMessages runtimeMessages) runtimeMessages.Message -= ForwardRuntimeMessage;
            await readersCancellation.CancelAsync();
            data.Writer.TryComplete();
            bool readersStopped=false;
            try { await Task.WhenAll(workers.Append(writer)).WaitAsync(TimeSpan.FromSeconds(6));readersStopped=true; }
            catch (Exception ex) { if (ex is not OperationCanceledException) errors.Add(ex); }
            if(readersStopped)while(data.Reader.TryRead(out var pending))Interlocked.Add(ref pendingBytes,-pending.Bytes);
            lock (gate)
            {
                active?.Fail(new IOException("运行已结束，当前采集未完成。"));
            }
            try { await control.DisposeAsync(); } catch (Exception ex) { errors.Add(ex); }
            if (!ready.Task.IsCompleted) ready.TrySetException(new IOException("连接已结束。"));
            if(!connectionReady.Task.IsCompleted)connectionReady.TrySetException(new IOException("接口连接已结束。"));
            Message?.Invoke(!runRequested.Task.IsCompleted?"待机接口已关闭，未启动通道采集或监听。":readersStopped?"连续采集及事件监听已结束。":"事件监听未确认全部退出，详情见会话异常。");
        }
        if (errors.Count > 0) throw new AggregateException("Algocade 会话结束时存在错误。", errors.Distinct());
    }
    private void ForwardRuntimeMessage(string line) => Message?.Invoke(line);

    private async Task WatchAsync(Task task)
    {
        try { await task; }
        catch (Exception ex) { failure.TrySetResult(ex); throw; }
    }
    private async Task AwaitOrFailure(Task task)
    {
        if (await Task.WhenAny(task, failure.Task) == failure.Task) throw await failure.Task;
        await task;
    }
    private async Task ReadAsync(string endpoint, TaskCompletionSource subscribed, CancellationToken ct)
    {
        var validator = new StreamValidator(runId, endpoint);
        try
        {
            await foreach (var item in transport.ObserveAsync(runId, endpoint, ct))
            {
                validator.Accept(item);
                if (item.Ready is not null) subscribed.TrySetResult();
                if (item.Update is not null)
                {
                    if (realtime is not null)
                    {
                        realtime(item.Update);
                        if (profile is not null && profile.CaptureEndpoints.Contains(endpoint))await EnqueueAsync(item.Update,false,ct);
                    }
                    else await EnqueueAsync(item.Update,true,ct);
                }
                if (item.Completed is { } terminal)
                {
                    CheckStatus(terminal);
                    streamTerminals.Enqueue(terminal);
                    if (terminal.State is RunState.Failed or RunState.Aborted || terminal.Errors.Count > 0)
                        Message?.Invoke($"运行终态 {terminal.State}：{string.Join("；", terminal.Errors)}");
                }
            }
            validator.End();
        }
        catch (Exception ex) { subscribed.TrySetException(ex); throw; }
    }
    private async ValueTask EnqueueAsync(DataUpdate update,bool wait,CancellationToken ct)
    {
        long bytes=update.CalculateSize()+256L;
        if(Interlocked.Add(ref pendingBytes,bytes)>bufferLimit)
        {
            Interlocked.Add(ref pendingBytes,-bytes);
            throw new IOException($"原始数据待写缓存超过{bufferLimit/(1024.0*1024):G}MiB；本次采集不完整，停止会话并保留错误记录。");
        }
        try
        {
            if(wait)await data.Writer.WriteAsync((update,bytes),ct);
            else if(!data.Writer.TryWrite((update,bytes)))throw new IOException("原始数据待写帧数超过缓存限制；本次采集不完整，连续听音不等待磁盘。");
        }
        catch {Interlocked.Add(ref pendingBytes,-bytes);throw;}
    }
    private async Task WriteAsync(CancellationToken ct)
    {
        await foreach (var pending in data.Reader.ReadAllAsync(ct))
        {
            try
            {
                var update=pending.Update;
                lock (gate)
                {
                // Continuous, run-scoped device observations are not a captured product and cannot be used as its data.
                if (update.Scope?.Kind != "capture")
                {
                    if (update.EndpointId != (profile?.Signal ?? WorkflowContract.Signal)) throw new InvalidDataException("图片或结果缺少 capture Scope，无法可靠关联正反转。");
                    continue;
                }
                if (active is null || seenScopes.Contains(update.Scope.Id)) throw new InvalidDataException("收到未触发或已经完成的采集 Scope。");
                active.Accept(update);
                }
            }
            finally{Interlocked.Add(ref pendingBytes,-pending.Bytes);}
        }
    }
    private void CheckStatus(RunStatus value)
    {
        if (value.RunId != runId || value.State == RunState.Unspecified) throw new InvalidDataException("运行状态身份不匹配。");
    }
    private async Task PollAsync(CancellationToken ct)
    {
        var previousWarnings = "";
        while (true)
        {
            var value = await transport.StatusAsync(runId);
            CheckStatus(value);
            Volatile.Write(ref status, value);
            if (value.ArchivePath.Length > 0) CommittedArchivePath = value.ArchivePath;
            var warnings = string.Join("；", value.Warnings);
            if (warnings.Length > 0 && warnings != previousWarnings) { Message?.Invoke("Algocade 提示：" + warnings); previousWarnings = warnings; }
            if (WorkflowContract.IsTerminal(value.State)) return;
            await Task.Delay(100, ct);
        }
    }
    private async Task WaitTriggerAsync(string trigger, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        while (Volatile.Read(ref status) is not { State: RunState.Running } current || !current.ReadyTriggerIds.Contains(trigger))
        {
            if (execution is { IsCompleted: true }) { await execution; throw new IOException("运行已结束。"); }
            if (failure.Task.IsCompleted) throw await failure.Task;
            await Task.Delay(50, timeout.Token);
        }
    }
    private Task FireAsync(string trigger) => control.FireTriggerAsync(trigger,
        id => Volatile.Read(ref status) is { State: RunState.Running } value && value.ReadyTriggerIds.Contains(id),
        (id, sequence) => transport.TriggerAsync(runId, id, sequence));

    public async Task<CaptureResult> CaptureAsync(string serialNumber, MotorDirection direction, string archiveRoot, CancellationToken cancellationToken)
    {
        if (!IsReady) throw new InvalidOperationException("请先连接 Algocade。");
        if (Interlocked.CompareExchange(ref capturing, 1, 0) != 0) throw new InvalidOperationException("采集正在进行。");
        IClientCaptureArchive? archive = null;
        bool dispatched = false;
        try
        {
            await WaitTriggerAsync(WorkflowContract.StartTrigger, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            lock (gate)
            {
                if (closing) throw new OperationCanceledException("会话正在关闭。");
                archive = archiveFactory?.Invoke(archiveRoot, serialNumber, direction, runId, profile)
                    ?? new CaptureArchive(archiveRoot, serialNumber, direction, runId, profile);
                active = archive; // Bind SN and direction BEFORE trigger: data may precede the acknowledgment.
            }
            cancellationToken.ThrowIfCancellationRequested();
            dispatched = true;
            CaptureTriggering?.Invoke();
            await FireAsync(WorkflowContract.StartTrigger);
            // The authored Workflow owns the 3-second sample window. A UI sleep cannot define its sample boundary.
            var result = await archive.Completion.WaitAsync(TimeSpan.FromSeconds(60), profile is null ? cancellationToken : CancellationToken.None);
            lock (gate) { seenScopes.Add(result.ScopeId); active = null; }
            return result;
        }
        catch (Exception originalError)
        {
            lock (gate) archive?.Fail(originalError);
            if (profile is not null && !dispatched)
            {
                lock (gate) active = null;
                throw; // No trigger was sent: cancel a queued request without disrupting continuous listening.
            }
            // An uncertain trigger is never retried as a new direction or new product.
            try { await CloseAsync(); }
            catch (Exception cleanupError) { throw new AggregateException(originalError, cleanupError); }
            throw;
        }
        finally { archive?.Dispose(); Volatile.Write(ref capturing, 0); }
    }

    public Task CloseAsync()
    {
        lock (gate)
        {
            closing = true;
            return shutdown ??= Task.Run(ShutdownAsync);
        }
    }
    private async Task ShutdownAsync()
    {
        List<Exception> errors = [];
        Message?.Invoke(runRequested.Task.IsCompleted?"请求结束连续采集，事件监听保留至Runtime终态及数据收尾。":"关闭待机接口连接，通道尚未启动。");
        IClientCaptureArchive? capture;
        lock (gate) capture = active;
        if (capture is not null && !capture.Completion.IsCompleted && Volatile.Read(ref status)?.ReadyTriggerIds.Contains(WorkflowContract.EndTrigger) == true)
        {
            try { await FireAsync(WorkflowContract.EndTrigger); await capture.Completion.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (Exception ex) { lock (gate) capture.Fail(ex); errors.Add(ex); }
        }
        if (execution is { IsCompleted: false })
        {
            try { await control.StopAsync(async () =>
            {
                var current = Volatile.Read(ref status);
                if (current is not null && !WorkflowContract.IsTerminal(current.State))
                {
                    var stopped = await transport.StopAsync(runId);
                    CheckStatus(stopped);
                }
            }); }
            catch (Exception ex) { failure.TrySetResult(ex); errors.Add(ex); }
        }
        if (execution is not null)
        {
            try { await execution.WaitAsync(TimeSpan.FromSeconds(20)); }
            catch (TimeoutException ex)
            {
                failure.TrySetResult(new TimeoutException("运行停止超时，转入关闭 stdin 的清理流程。", ex));
                errors.Add(ex);
                try { await execution; } catch (Exception failureError) { errors.Add(failureError); }
            }
            catch (Exception ex) { errors.Add(ex); }
        }
        if (errors.Count > 0) throw new AggregateException(errors);
    }
    public async ValueTask DisposeAsync() => await CloseAsync();
}
