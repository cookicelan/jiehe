using Jiehe.Algocade.Core.Interfaces;
using Jiehe.Algocade.Core.Models;
using Jiehe.Algocade.Core.Services;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace Jiehe.Algocade.Infrastructure.Audio;

/// <summary>Dedicated audio thread. No SDK, UI, disk or model calls on the producer path.</summary>
public sealed class WindowsAudioMonitor : IAudioMonitor
{
    private readonly object gate = new();
    private readonly AutoResetEvent wake = new(false);
    private readonly AudioRingBuffer buffer;
    private readonly BenchDiagnostics? diagnostics;
    private readonly Thread worker;
    private readonly TaskCompletionSource stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private StationId? selected;
    private string? error;
    private int revision;
    private bool disposed;
    public StationId? SelectedStation { get { lock (gate) return selected; } }
    public string? Error => Volatile.Read(ref error);
    public double Volume { get => buffer.Volume; set => buffer.Volume = value; }
    public double Gain { get=>buffer.Gain;set=>buffer.Gain=value; }
    public WindowsAudioMonitor(BenchDiagnostics? diagnostics = null)
    {
        this.diagnostics = diagnostics;
        buffer = new AudioRingBuffer(diagnostics);
        worker = new Thread(Play) { IsBackground = true, Name = "Jiehe realtime audio" };
        if (OperatingSystem.IsWindows()) worker.Priority = ThreadPriority.AboveNormal;
        worker.Start();
    }
    public void Select(StationId? station)
    {
        lock (gate)
        {
            if (selected == station || disposed) return;
            diagnostics?.AudioStopped();
            selected = station; revision++; buffer.Reset(); error = null; wake.Set();
        }
    }
    public void Push(SignalFrame frame)
    {
        lock (gate)
        {
            if (selected != frame.Station || disposed || frame.Samples.Length == 0) return;
            if (frame.Unit != "g" || frame.SampleRate is < 1000 or > 192000 || !double.IsFinite(frame.SampleRate))
            { error = "听音信号单位或采样率无效"; diagnostics?.AudioError(error); return; }
            if (buffer.Rate != (int)Math.Round(frame.SampleRate)) { buffer.Configure((int)Math.Round(frame.SampleRate)); revision++; }
            buffer.Append(frame.Samples); wake.Set();
        }
    }
    private void Play()
    {
        WaveOutEvent? output = null;
        int applied = -1;
        try
        {
            while (true)
            {
                int version; bool enabled;
                lock (gate) { if (disposed) break; version = revision; enabled = selected is not null && buffer.Rate > 0; }
                if (enabled && version != applied && buffer.BufferedSamples < buffer.Rate * .04)
                { wake.WaitOne(10); continue; } // Prime 40 ms once, instead of starting with an empty playback queue.
                if (version != applied)
                {
                    try
                    {
                        output?.Stop(); output?.Dispose(); output = null;
                        if (enabled)
                        {
                            var candidate = new WaveOutEvent { DesiredLatency = 60, NumberOfBuffers = 3 };
                            output = candidate;
                            candidate.PlaybackStopped += (_, e) => { if (e.Exception is not null) { Volatile.Write(ref error, e.Exception.Message); diagnostics?.AudioError(e.Exception.Message); } };
                            var resampler = new WdlResamplingSampleProvider(buffer, 48000);
                            candidate.Init(new SampleToWaveProvider16(new GenerationGate(resampler, () =>
                            { lock (gate) return !disposed && selected is not null && revision == version; }, diagnostics)));
                            diagnostics?.AudioStarted();
                            candidate.Play();
                        }
                    }
                    catch (Exception ex) { Volatile.Write(ref error, ex.Message); diagnostics?.AudioError(ex.Message); diagnostics?.AudioStopped(); output?.Dispose(); output = null; }
                    applied = version;
                }
                wake.WaitOne(10);
            }
        }
        finally
        {
            try { output?.Stop(); output?.Dispose(); } catch (Exception ex) { Volatile.Write(ref error, ex.Message); }
            stopped.TrySetResult();
        }
    }
    private sealed class GenerationGate(ISampleProvider source, Func<bool> enabled, BenchDiagnostics? diagnostics) : ISampleProvider
    {
        public WaveFormat WaveFormat => source.WaveFormat;
        public int Read(float[] values, int offset, int count)
        {
            int read = source.Read(values, offset, count);
            if (!enabled()) Array.Clear(values, offset, read); // Also mute resampler filter history immediately.
            else diagnostics?.AudioCallback(count);
            return read;
        }
    }
    public async ValueTask DisposeAsync()
    {
        lock (gate) { if (!disposed) { diagnostics?.AudioStopped(); disposed = true; selected = null; buffer.Reset(); wake.Set(); } }
        await stopped.Task.ConfigureAwait(false);
    }
}

public sealed class AudioRingBuffer : ISampleProvider
{
    private readonly BenchDiagnostics? diagnostics;
    public AudioRingBuffer(BenchDiagnostics? diagnostics = null) { this.diagnostics = diagnostics; }
    private readonly object gate = new();
    private float[] ring = new float[10240];
    private int head, count;
    private double previousInput, previousOutput, coefficient;
    private double volume = .3;
    private double gain=1;
    public int Rate { get; private set; }
    public WaveFormat WaveFormat => WaveFormat.CreateIeeeFloatWaveFormat(Rate, 1);
    public int BufferedSamples { get { lock (gate) return count; } }
    public double Volume { get => Volatile.Read(ref volume); set => Volatile.Write(ref volume, double.IsFinite(value) ? Math.Clamp(value, 0, 1) : 0); }
    public double Gain { get=>Volatile.Read(ref gain);set=>Volatile.Write(ref gain,double.IsFinite(value)?Math.Clamp(value,1,1000):1); }
    public void Configure(int rate)
    {
        if (rate is < 1000 or > 192000) throw new ArgumentOutOfRangeException(nameof(rate));
        lock (gate) { Rate = rate; ring = new float[rate / 5]; coefficient = Math.Exp(-2 * Math.PI * 10 / rate); Reset(); }
    }
    public void Append(double[] samples)
    {
        int dropped = 0;
        lock (gate)
        {
            foreach (var sample in samples)
            {
                double input = double.IsFinite(sample) ? sample : 0;
                double filtered = coefficient * (previousOutput + input - previousInput);
                previousInput = input; previousOutput = filtered;
                if (count == ring.Length) { head = (head + 1) % ring.Length; count--; dropped++; }
                ring[(head + count++) % ring.Length] = (float)Math.Clamp(filtered / 5, -1, 1);
            }
        }
        if (dropped > 0) diagnostics?.AudioDropped(dropped);
    }
    public int Read(float[] values, int offset, int length)
    {
        int available;
        lock (gate)
        {
            available = Math.Min(length, count);
            double amplification=Gain,level=Volume;
            for (int i = 0; i < available; i++) { values[offset + i] = (float)(Math.Clamp(ring[head]*amplification,-1,1)*level); head = (head + 1) % ring.Length; }
            count -= available; Array.Clear(values, offset + available, length - available);
        }
        diagnostics?.AudioRead(length, available);
        return length;
    }
    public void Reset() { lock (gate) { head = count = 0; previousInput = previousOutput = 0; } }
}
