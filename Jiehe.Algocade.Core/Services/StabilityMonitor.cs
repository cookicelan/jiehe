using System.Threading.Channels;
using Jiehe.Algocade.Core.Models;

namespace Jiehe.Algocade.Core.Services;

public sealed class StabilityMonitor : IAsyncDisposable
{
    private readonly Channel<SignalFrame> queue = Channel.CreateBounded<SignalFrame>(new BoundedChannelOptions(16)
        { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
    private readonly Dictionary<StationId, List<double>> samples = [];
    private readonly Dictionary<StationId, (string Generation, long Next, double Rate)> cursor = [];
    private readonly Dictionary<StationId, string> status = [];
    private readonly Task worker;
    public StabilityMonitor() => worker = Task.Run(ProcessAsync);
    public string GetStatus(StationId station) { lock (status) return status.GetValueOrDefault(station, "数据不足"); }
    public void Push(SignalFrame frame) => queue.Writer.TryWrite(frame);
    private async Task ProcessAsync()
    {
        await foreach (var frame in queue.Reader.ReadAllAsync())
        {
            if (frame.Unit != "g" || frame.SampleRate is < 1000 or > 192000 || !double.IsFinite(frame.SampleRate)) continue;
            if (!samples.TryGetValue(frame.Station, out var pending)) samples[frame.Station] = pending = [];
            if (!cursor.TryGetValue(frame.Station, out var last) || last.Generation != frame.Generation || last.Next != frame.StartIndex || last.Rate != frame.SampleRate || frame.Replace)
            { pending.Clear(); lock (status) status[frame.Station] = "数据不足"; }
            cursor[frame.Station] = (frame.Generation, frame.StartIndex + frame.Samples.Length, frame.SampleRate);
            pending.AddRange(frame.Samples);
            int count = (int)Math.Round(frame.SampleRate * .1);
            while (pending.Count >= count * 3)
            {
                var block = pending.GetRange(0, count * 3).ToArray(); pending.RemoveRange(0, count * 3);
                var stable = Evaluate(block, count, frame.SampleRate);
                lock (status) status[frame.Station] = stable ? "平稳（旁路记录）" : "未平稳（不拦截）";
            }
        }
    }
    public static bool Evaluate(double[] block, int count, double rate)
    {
        if (count < 1 || block.Length != count * 3 || !double.IsFinite(rate) || rate <= 0) return false;
        var medians = new double[3];
        for (int w = 0; w < 3; w++)
        {
            var window = block.AsSpan(w * count, count).ToArray();
            if (window.Any(x => !double.IsFinite(x)) || Math.Sqrt(window.Sum(x => x * x) / count) > .3 + 1e-12) return false;
            Array.Sort(window);
            medians[w] = count % 2 == 0 ? window[count / 2 - 1] / 2 + window[count / 2] / 2 : window[count / 2];
            if (Math.Abs(medians[w]) > .3 + 1e-12) return false;
        }
        return Math.Max(Math.Abs(medians[1] - medians[0]), Math.Abs(medians[2] - medians[1])) / (count / rate) <= .1 + 1e-12;
    }
    public async ValueTask DisposeAsync() { queue.Writer.TryComplete(); await worker.ConfigureAwait(false); }
}
