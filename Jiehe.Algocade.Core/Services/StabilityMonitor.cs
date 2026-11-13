using System.Threading.Channels;
using Jiehe.Algocade.Core.Models;

namespace Jiehe.Algocade.Core.Services;

public sealed class StabilityMonitor(Func<double>? clock=null) : IAsyncDisposable
{
    private const double MaxMedianSlopeGPerSecond = 3.0; // 0.3 g between adjacent 0.1-second segments.
    private readonly object gate=new();
    private readonly Func<double> now=clock??(()=>System.Diagnostics.Stopwatch.GetTimestamp()/(double)System.Diagnostics.Stopwatch.Frequency);
    private readonly Channel<(SignalFrame Frame,long Epoch,double Received)> queue = Channel.CreateBounded<(SignalFrame,long,double)>(new BoundedChannelOptions(16)
        { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
    private readonly Dictionary<StationId, List<double>> samples = [];
    private readonly Dictionary<StationId, (string Generation, long Next, double Rate)> cursor = [];
    private readonly Dictionary<StationId,long> epochs=[],processedEpochs=[];
    private readonly Dictionary<StationId,(bool Stable,double Received)> readings=[];
    private Task? worker;
    public void Reset(StationId station)
    {lock(gate){epochs[station]=epochs.GetValueOrDefault(station)+1;readings.Remove(station);}}
    public bool IsStable(StationId station)
    {lock(gate)return readings.TryGetValue(station,out var value)&&value.Stable&&now()-value.Received<=.5;}
    public string GetStatus(StationId station)
    {
        lock(gate)return !readings.TryGetValue(station,out var value)?"数据不足（需连续0.3秒）":now()-value.Received>.5?"等待新数据":value.Stable?"已稳定":"未稳定";
    }
    public void Push(SignalFrame frame)
    {
        lock(gate){worker??=Task.Run(ProcessAsync);queue.Writer.TryWrite((frame,epochs.GetValueOrDefault(frame.Station),now()));}
    }
    private async Task ProcessAsync()
    {
        await foreach (var item in queue.Reader.ReadAllAsync())
        {
            var frame=item.Frame;
            if (frame.Unit != "g" || frame.SampleRate is < 1000 or > 192000 || !double.IsFinite(frame.SampleRate)) continue;
            lock(gate){if(epochs.GetValueOrDefault(frame.Station)!=item.Epoch)continue;}
            if (!samples.TryGetValue(frame.Station, out var pending)) samples[frame.Station] = pending = [];
            if(!processedEpochs.TryGetValue(frame.Station,out long epoch)||epoch!=item.Epoch)
            {pending.Clear();cursor.Remove(frame.Station);processedEpochs[frame.Station]=item.Epoch;}
            if (!cursor.TryGetValue(frame.Station, out var last) || last.Generation != frame.Generation || last.Next != frame.StartIndex || last.Rate != frame.SampleRate || frame.Replace)
            { pending.Clear(); lock(gate){if(epochs.GetValueOrDefault(frame.Station)==item.Epoch)readings.Remove(frame.Station);} }
            cursor[frame.Station] = (frame.Generation, frame.StartIndex + frame.Samples.Length, frame.SampleRate);
            pending.AddRange(frame.Samples);
            int count = (int)Math.Round(frame.SampleRate * .1);
            while (pending.Count >= count * 3)
            {
                var block = pending.GetRange(0, count * 3).ToArray(); pending.RemoveRange(0, count * 3);
                var stable = Evaluate(block, count, frame.SampleRate);
                lock(gate){if(epochs.GetValueOrDefault(frame.Station)==item.Epoch)readings[frame.Station]=(stable,item.Received);}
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
            if (window.Any(x => !double.IsFinite(x))) return false;
            Array.Sort(window);
            medians[w] = count % 2 == 0 ? window[count / 2 - 1] / 2 + window[count / 2] / 2 : window[count / 2];
        }
        return Math.Max(Math.Abs(medians[1] - medians[0]), Math.Abs(medians[2] - medians[1])) / (count / rate)
            <= MaxMedianSlopeGPerSecond + 1e-12;
    }
    public async ValueTask DisposeAsync() { queue.Writer.TryComplete(); if(worker is not null)await worker.ConfigureAwait(false); }
}
