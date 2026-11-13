using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Jiehe.Algocade.Core.Services;
using Jiehe.Algocade.Infrastructure.Algocade;

namespace Jiehe.Algocade.Infrastructure.Logging;

public sealed class BenchDiagnosticLog : IAsyncDisposable
{
    private readonly BenchDiagnostics diagnostics;
    private readonly Channel<string> rows = Channel.CreateBounded<string>(new BoundedChannelOptions(64) { FullMode = BoundedChannelFullMode.Wait, SingleReader = true });
    private readonly CancellationTokenSource timerStop = new();
    private readonly Task writer, timer;
    public string DirectoryPath { get; }
    public string? Error { get; private set; }
    private int disposed;
    public BenchDiagnosticLog(string root, WorkflowProfile profile, BenchDiagnostics diagnostics)
    {
        this.diagnostics = diagnostics;
        DirectoryPath = Path.Combine(root, "logs", $"{DateTime.Now:yyyyMMdd}", "诊断", $"{DateTime.Now:yyyyMMdd_HHmmss_fff}_{profile.Station}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(DirectoryPath);
        File.WriteAllBytes(Path.Combine(DirectoryPath, "session.json"), JsonSerializer.SerializeToUtf8Bytes(new
        {
            station = profile.Title, profile.Workflow, contract_hash = profile.Hash, started = DateTimeOffset.Now,
            system = RuntimeInformation.OSDescription, framework = RuntimeInformation.FrameworkDescription,
            processor_count = Environment.ProcessorCount, is_64bit = Environment.Is64BitProcess,
            late_threshold_ms = diagnostics.LateThresholdMs,
            note = "软件侧连续性验证；不能替代耳机回录/现场听感。机构状态以运动控制日志为准。"
        }, new JsonSerializerOptions { WriteIndented = true }));
        writer = Task.Run(WriteAsync); timer = Task.Run(TickAsync);
    }
    public void Capture(CaptureTiming timing) => Enqueue(JsonSerializer.Serialize(new { kind = "capture", time = DateTimeOffset.Now, capture = timing }));
    public void Message(string text) => Enqueue(JsonSerializer.Serialize(new {kind="message",time=DateTimeOffset.Now,text}));
    private void Enqueue(string line)
    { if (!rows.Writer.TryWrite(line)) diagnostics.DiagnosticWriteDropped(); }
    private async Task TickAsync()
    {
        try
        {
            using var ticks = new PeriodicTimer(TimeSpan.FromSeconds(1));
            while (await ticks.WaitForNextTickAsync(timerStop.Token))
            {
                foreach (var incident in diagnostics.DrainIncidents()) Enqueue(JsonSerializer.Serialize(new { kind = "stall", incident }));
                Enqueue(JsonSerializer.Serialize(new { kind = "sample", time = DateTimeOffset.Now, metrics = diagnostics.Snapshot() }));
            }
        }
        catch (OperationCanceledException) { }
    }
    private async Task WriteAsync()
    {
        try
        {
            await using var file = new FileStream(Path.Combine(DirectoryPath, "performance.jsonl"), FileMode.CreateNew, FileAccess.Write, FileShare.Read, 16384, FileOptions.Asynchronous);
            await using var text = new StreamWriter(file, new UTF8Encoding(false));
            await foreach (string row in rows.Reader.ReadAllAsync()) { await text.WriteLineAsync(row); await text.FlushAsync(); }
            await text.FlushAsync(); file.Flush(true);
        }
        catch (Exception ex) { Error = "诊断日志写入失败：" + ex.Message; rows.Writer.TryComplete(ex); }
    }
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) { await writer; return; }
        await timerStop.CancelAsync(); await timer;
        foreach (var incident in diagnostics.DrainIncidents()) Enqueue(JsonSerializer.Serialize(new { kind = "stall", incident }));
        Enqueue(JsonSerializer.Serialize(new { kind = "final", time = DateTimeOffset.Now, metrics = diagnostics.Snapshot() }));
        rows.Writer.TryComplete(); await writer;
        var snapshot = diagnostics.Snapshot();
        try
        {
            await File.WriteAllBytesAsync(Path.Combine(DirectoryPath, "summary.json"), JsonSerializer.SerializeToUtf8Bytes(snapshot, new JsonSerializerOptions { WriteIndented = true }));
            await File.WriteAllTextAsync(Path.Combine(DirectoryPath, "检查摘要.txt"),
                $"完整采集：{snapshot.CompleteCaptures}次；失败采集：{snapshot.FailedCaptures}次；运行异常：{snapshot.RuntimeErrors}次\n试听时长：{snapshot.ListeningSeconds:F1}秒\n接收批数：{snapshot.Batches}\n连续样本索引缺失/异常：{snapshot.MissingSourceSamples}\n数据到达迟延：{snapshot.SourceLateIntervals}次\n最大到达间隔：{snapshot.MaxSourceGapMs:F1}ms\n音频补零：{snapshot.Underruns}次 / {snapshot.MissingAudioSamples}点\n启动前200ms缺样：{snapshot.StartupMissingAudioSamples}点（单列）\n丢弃旧音频：{snapshot.DroppedAudioSamples}点\n播放供数回调迟延：{snapshot.LateAudioCallbacks}次\n音频错误：{snapshot.AudioErrors}次\n诊断日志丢弃：{snapshot.DiagnosticWriteDrops}行\n日志错误：{Error ?? "无"}\n\n这些是软件侧供数统计，不等于耳机实际声音无卡顿。请结合现场听音或声卡回录。\n");
        }
        catch (Exception ex) { Error = "诊断摘要保存失败：" + ex.Message; }
        timerStop.Dispose();
    }
}
