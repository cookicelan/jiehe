using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Jiehe.Algocade.Infrastructure.Algocade;

// 每个 Run 创建一个实例；UI、启动主循环和收尾必须共用此实例。
// 委托仅发送有期限的异步 RPC，不更新 UI，不同步等待网络。
public sealed class WorkflowClientControl : IAsyncDisposable
{
    private readonly object gate = new();
    private readonly CancellationTokenSource preparation = new();
    private readonly Dictionary<string, ulong> sequences = new(StringComparer.Ordinal);
    private Task? start, stop, seal;
    private Task triggers = Task.CompletedTask;
    private bool stopping, closed, disposed;

    public CancellationToken PreparationToken => preparation.Token;

    public Task StartAsync(Func<Task> sendStart)
    {
        lock (gate)
        {
            if (closed || stopping) return Task.FromException(new OperationCanceledException("启动已取消。"));
            if (start is not null) return Task.FromException(new InvalidOperationException("Start 只能派发一次。"));
            var completion = NewCompletion();
            start = completion.Task;
            _ = CompleteAsync(sendStart, completion);
            return start;
        }
    }

    public Task StopAsync(Func<Task> sendStop)
    {
        lock (gate)
        {
            if (closed) return seal ?? Task.CompletedTask;
            if (stop is not null) return stop;
            stopping = true; // 立即拒绝新触发，不能等 Stop RPC 返回才禁用。
            var completion = NewCompletion();
            stop = completion.Task;
            var started = start;
            var pendingTriggers = triggers;
            _ = CompleteAsync(async () =>
            {
                if (started is null) { await preparation.CancelAsync().ConfigureAwait(false); return; }
                // Start 结果不确定时禁止补发 Stop；调用方转入关闭 stdin 的收尾路径。
                await started.ConfigureAwait(false);
                await IgnoreFailureAsync(pendingTriggers).ConfigureAwait(false);
                await sendStop().ConfigureAwait(false);
            }, completion);
            return stop;
        }
    }

    public Task FireTriggerAsync(string triggerId, Func<string, bool> isReady,
        Func<string, ulong, Task<ulong>> sendTrigger)
    {
        lock (gate)
        {
            if (closed || stopping || start is not { IsCompletedSuccessfully: true })
                return Task.FromException(new InvalidOperationException("当前不能发送触发。"));
            var previous = triggers;
            var completion = NewCompletion();
            triggers = completion.Task;
            _ = CompleteAsync(async () =>
            {
                await IgnoreFailureAsync(previous).ConfigureAwait(false);
                if (!isReady(triggerId)) throw new InvalidOperationException("触发输入尚未就绪。");
                var sequence = sequences.GetValueOrDefault(triggerId) + 1;
                if (sequence > long.MaxValue) throw new InvalidOperationException("触发序号已耗尽，请创建新的 Run。");
                var receipt = await sendTrigger(triggerId, sequence).ConfigureAwait(false);
                if (receipt != sequence) throw new InvalidOperationException("触发确认序号不匹配。");
                sequences[triggerId] = sequence;
                // 失败不推进序号。该输入的下次尝试重发同一请求，不能解释为新的一次采集。
            }, completion);
            return triggers;
        }
    }

    // 终态后、ReleaseRun 前调用；异常收尾也调用。禁止新控制，并排空所有已接受请求。
    // 此方法不发送 Stop，也不意味着设备已清理；运行终态和进程退出仍由主循环确认。
    public Task SealAsync()
    {
        lock (gate)
        {
            if (seal is not null) return seal;
            closed = true;
            seal = Task.WhenAll(start ?? Task.CompletedTask, stop ?? Task.CompletedTask, triggers);
            return seal;
        }
    }

    public async ValueTask DisposeAsync()
    {
        try { await SealAsync().ConfigureAwait(false); }
        finally
        {
            lock (gate)
            {
                if (!disposed) { disposed = true; preparation.Dispose(); }
            }
        }
    }

    private static TaskCompletionSource NewCompletion()
        => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static async Task CompleteAsync(Func<Task> action, TaskCompletionSource completion)
    {
        try { await action().ConfigureAwait(false); completion.TrySetResult(); }
        catch (Exception error) { completion.TrySetException(error); }
    }

    private static async Task IgnoreFailureAsync(Task task)
    {
        try { await task.ConfigureAwait(false); }
        catch (Exception) { /* 原请求的调用方负责报告错误；失败不阻止停止或重试。 */ }
    }
}
