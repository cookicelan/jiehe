using System.Text;
using System.Threading.Channels;

namespace Jiehe.Algocade.Infrastructure.Logging;

public sealed class RuntimeLogService : IAsyncDisposable
{
    private readonly Channel<string> queue = Channel.CreateBounded<string>(512);
    private readonly string root;
    private readonly Task writer;
    public string? Error { get; private set; }
    public RuntimeLogService(string root) { this.root = root; writer = Task.Run(WriteAsync); }
    public void Write(string line) { if (!queue.Writer.TryWrite(line)) Error = "日志队列已满或已关闭。"; }
    private async Task WriteAsync()
    {
        await foreach (var line in queue.Reader.ReadAllAsync())
        {
            try { Directory.CreateDirectory(root); await File.AppendAllTextAsync(Path.Combine(root, DateTime.Now.ToString("yyyyMMdd") + ".log"), line + Environment.NewLine, new UTF8Encoding(false)).ConfigureAwait(false); }
            catch (Exception ex) { Error = ex.Message; }
        }
    }
    public async ValueTask DisposeAsync() { queue.Writer.TryComplete(); await writer.ConfigureAwait(false); }
}
