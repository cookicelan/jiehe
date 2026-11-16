using Jiehe.Algocade.Core;
using System.Threading.Channels;
using Jiehe.Algocade.Infrastructure.Compatibility;
using System.Collections.Concurrent;
using Algocade.Workflow.Protocol;

namespace Jiehe.Algocade.Infrastructure.Algocade;

public sealed class WorkflowSession(IRuntimeTransport transport, Action<DataUpdate>? realtime = null) : ICaptureSession, IAsyncDisposable
{
    private readonly WorkflowClientControl control = new();
    private readonly CancellationTokenSource readersCancellation = new();
    private readonly object gate = new();
    private readonly Channel<DataUpdate> data = Channel.CreateBounded<DataUpdate>(new BoundedChannelOptions(16)
        { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
    private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<Exception> failure = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly HashSet<string> seenScopes = [];
    private readonly ConcurrentQueue<RunStatus> streamTerminals = new();
    private Task? execution, shutdown;
    private RunStatus? status;
    private CaptureArchive? active;
    private string runId = "";
    private bool closing;
    private int capturing;
    public event Action<string>? Message;
    public bool IsReady => ready.Task.IsCompletedSuccessfully && !closing && execution is { IsCompleted: false };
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

    public Task StartAsync()
    {
        lock (gate)
        {
            if (closing) throw new InvalidOperationException("当前会话已关闭，请新建连接。");
            execution ??= Task.Run(ExecuteAsync);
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
            Message?.Invoke("启动 Algocade 并校验接口…");
            await transport.ConnectAsync(control.PreparationToken);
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
            await control.StartAsync(async () =>
            {
                var started = await transport.StartAsync(runId);
                CheckStatus(started);
                Volatile.Write(ref status, started);
                if (started.State != RunState.Running) throw new IOException("Start 未返回 RUNNING 状态。");
            });
            ready.TrySetResult();
            Message?.Invoke("Algocade 已连接，等待采集触发。");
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
            errors.Add(ex);
            ready.TrySetException(ex);
            lock (gate) active?.Fail(ex);
        }
        finally
        {
            lock (gate) closing = true;
            try { await control.SealAsync(); } catch (Exception ex) { errors.Add(ex); }
            // Closing stdin leaves the runtime its EOF cleanup budget; reader cancellation is deliberately later.
            try { await transport.DisposeAsync(); } catch (Exception ex) { errors.Add(ex); }
            await readersCancellation.CancelAsync();
            data.Writer.TryComplete();
            try { await Task.WhenAll(workers.Append(writer)).WaitAsync(TimeSpan.FromSeconds(6)); }
            catch (Exception ex) { if (ex is not OperationCanceledException) errors.Add(ex); }
            lock (gate)
            {
                active?.Fail(new IOException("运行已结束，当前采集未完成。"));
            }
            try { await control.DisposeAsync(); } catch (Exception ex) { errors.Add(ex); }
            if (!ready.Task.IsCompleted) ready.TrySetException(new IOException("连接已结束。"));
        }
        if (errors.Count > 0) throw new AggregateException("Algocade 会话结束时存在错误。", errors.Distinct());
    }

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
                    if (realtime is not null) realtime(item.Update);
                    else await data.Writer.WriteAsync(item.Update, ct);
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
    private async Task WriteAsync(CancellationToken ct)
    {
        await foreach (var update in data.Reader.ReadAllAsync(ct))
        {
            lock (gate)
            {
                // Continuous, run-scoped device observations are not a captured product and cannot be used as its data.
                if (update.Scope?.Kind != "capture")
                {
                    if (update.EndpointId != WorkflowContract.Signal) throw new InvalidDataException("图片或结果缺少 capture Scope，无法可靠关联正反转。");
                    continue;
                }
                if (active is null || seenScopes.Contains(update.Scope.Id)) throw new InvalidDataException("收到未触发或已经完成的采集 Scope。");
                active.Accept(update);
            }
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
        CaptureArchive? archive = null;
        try
        {
            await WaitTriggerAsync(WorkflowContract.StartTrigger, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            lock (gate)
            {
                if (closing) throw new OperationCanceledException("会话正在关闭。");
                archive = new CaptureArchive(archiveRoot, serialNumber, direction, runId);
                active = archive; // Bind SN and direction BEFORE trigger: data may precede the acknowledgment.
            }
            await FireAsync(WorkflowContract.StartTrigger);
            // The authored Workflow owns the 3-second sample window. A UI sleep cannot define its sample boundary.
            var result = await archive.Completion.WaitAsync(TimeSpan.FromSeconds(60), cancellationToken);
            lock (gate) { seenScopes.Add(result.ScopeId); active = null; }
            return result;
        }
        catch (Exception originalError)
        {
            lock (gate) archive?.Fail(originalError);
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
        CaptureArchive? capture;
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
