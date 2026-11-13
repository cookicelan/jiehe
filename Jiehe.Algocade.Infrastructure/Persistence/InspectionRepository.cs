using System.Text.Json;
using System.Threading.Channels;
using System.Collections.Concurrent;
using Jiehe.Algocade.Core;
using Jiehe.Algocade.Core.Interfaces;
using Jiehe.Algocade.Core.Models;

namespace Jiehe.Algocade.Infrastructure.Persistence;

public static class ArchiveNameBuilder
{
    public static string Safe(string text) => new(text.Take(40).Select(x => Path.GetInvalidFileNameChars().Contains(x) || char.IsControl(x) ? '_' : x).ToArray());
    public static string Direction(InspectionRecord record, MotorDirection direction)
        => $"{(record.Verdict is "OK" or "NG" ? record.Verdict : "未判定")}_{Safe(record.Settings.Line)}_{Safe(record.Settings.Series)}_{Safe(record.Settings.MotorModel)}_{record.Started:yyyyMMdd_HHmmss}_{(direction == MotorDirection.Forward ? "正转" : "反转")}";
}

public sealed class InspectionRepository : IInspectionRepository, IAsyncDisposable
{
    private readonly string root;
    private readonly Channel<InspectionRecord> queue = Channel.CreateBounded<InspectionRecord>(256);
    private readonly Task writer;
    private readonly ConcurrentDictionary<string, InspectionRecord> cache = new();
    public IReadOnlyList<InspectionRecord> Snapshot() => cache.Values.ToArray();
    public event Action<string>? Error;
    public InspectionRepository(string root) { this.root = Path.GetFullPath(root); writer = Task.Run(WriteAsync); }
    public bool Enqueue(InspectionRecord record)
    {
        cache.AddOrUpdate(record.Id, record, (_, previous) => previous.Revision > record.Revision ? previous : record);
        return queue.Writer.TryWrite(record);
    }
    private async Task WriteAsync()
    {
        await foreach (var record in queue.Reader.ReadAllAsync())
        {
            try
            {
                if (cache.TryGetValue(record.Id, out var latest) && latest.Revision > record.Revision) continue;
                var directory = Path.Combine(root, "records", record.Started.ToString("yyyyMMdd")); Directory.CreateDirectory(directory);
                // Stable unique ID prevents same-second naming collisions and preserves updates to old products.
                var path = Path.Combine(directory, record.Id + ".json");
                var pending = path + ".tmp";
                var document = JsonSerializer.SerializeToNode(record)!;
                document["forward_name"] = ArchiveNameBuilder.Direction(record, MotorDirection.Forward);
                document["reverse_name"] = ArchiveNameBuilder.Direction(record, MotorDirection.Reverse);
                await File.WriteAllBytesAsync(pending, JsonSerializer.SerializeToUtf8Bytes(document, new JsonSerializerOptions { WriteIndented = true })).ConfigureAwait(false);
                File.Move(pending, path, true);
            }
            catch (Exception ex) { Error?.Invoke("业务记录保存失败：" + ex.Message); }
        }
    }
    public async Task<IReadOnlyList<InspectionRecord>> ReadAsync(CancellationToken ct = default)
    {
        var directory = Path.Combine(root, "records");
        if (!Directory.Exists(directory)) return [];
        var values = new List<InspectionRecord>();
        foreach (var path in Directory.EnumerateFiles(directory, "*.json", SearchOption.AllDirectories))
        {
            ct.ThrowIfCancellationRequested();
            try { var value = JsonSerializer.Deserialize<InspectionRecord>(await File.ReadAllTextAsync(path, ct).ConfigureAwait(false)); if (value is not null) { cache.TryAdd(value.Id, value); values.Add(cache[value.Id]); } }
            catch (Exception ex) when (ex is IOException or JsonException) { Error?.Invoke("业务记录无法读取：" + Path.GetFileName(path)); }
        }
        return values.OrderByDescending(x => x.Started).ToArray();
    }
    public async ValueTask DisposeAsync() { queue.Writer.TryComplete(); await writer.ConfigureAwait(false); }
}
