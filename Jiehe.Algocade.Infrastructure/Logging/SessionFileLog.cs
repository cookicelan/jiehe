using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;

namespace Jiehe.Algocade.Infrastructure.Logging;

/// <summary>Daily severity-separated append-only writes, serialized across application instances.</summary>
public sealed class SessionFileLog : IAsyncDisposable
{
    private sealed record Row(DateTimeOffset Time, string Text, bool IsError);
    private readonly Channel<Row> rows = Channel.CreateBounded<Row>(2048);
    private readonly string root;
    private readonly TimeProvider clock;
    private readonly Task writer;
    private long drops;
    private string? error;
    public string FilePath => PathFor(clock.GetLocalNow(), false);
    public string ErrorFilePath => PathFor(clock.GetLocalNow(), true);
    public string? Error => Volatile.Read(ref error);
    public long DroppedLines => Interlocked.Read(ref drops);
    public SessionFileLog(string root, TimeProvider? clock = null)
    {
        this.root = Path.GetFullPath(root); this.clock = clock ?? TimeProvider.System;
        Directory.CreateDirectory(this.root);
        Append(FilePath, []); Append(ErrorFilePath, []);
        writer = Task.Run(WriteAsync);
    }
    private string PathFor(DateTimeOffset date, bool isError) => Path.Combine(root, date.ToString("yyyyMMdd"), date.ToString("yyyyMMdd") + (isError ? "_error.log" : ".log"));
    public void Write(string line) => Enqueue(line, false);
    public void WriteError(string line) => Enqueue(line, true);
    private void Enqueue(string line, bool isError)
    {
        if (rows.Writer.TryWrite(new(clock.GetLocalNow(), line, isError))) return;
        Interlocked.Increment(ref drops); Volatile.Write(ref error, "日志队列已满或已关闭。");
    }
    private static void Append(string path, byte[] bytes)
    {
        string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path.ToUpperInvariant())));
        using var mutex = new Mutex(false, "JieheMotor_DailyLog_" + key);
        bool acquired;
        try { acquired = mutex.WaitOne(TimeSpan.FromSeconds(3)); }
        catch (AbandonedMutexException) { acquired = true; }
        if (!acquired) throw new IOException("等待当日日志写入锁超时。");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var file = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
            file.Write(bytes); file.Flush(true);
        }
        finally { mutex.ReleaseMutex(); }
    }
    private async Task WriteAsync()
    {
        await foreach (var row in rows.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try { Append(PathFor(row.Time, row.IsError), Encoding.UTF8.GetBytes(row.Text + Environment.NewLine)); }
            catch (Exception ex) { Volatile.Write(ref error, ex.ToString()); }
        }
    }
    public async ValueTask DisposeAsync() { rows.Writer.TryComplete(); await writer.ConfigureAwait(false); }
}
