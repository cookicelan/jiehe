using System;
using System.Threading;
using System.Threading.Tasks;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace BRCDAQdemo.Core
{
    // One instance per direction. No SDK calls, file IO or output-device calls in Append.
    public sealed class LiveAudioMonitor
    {
        private readonly IWavePlayer _output;
        private readonly LiveAudioBuffer _buffer;
        private readonly object _stopLock = new object();
        private Task _stopTask;
        private string _error;
        public string Error => Volatile.Read(ref _error);
        public long DroppedSamples => _buffer.DroppedSamples;
        public double Volume { set => _buffer.Volume = value; }

        private LiveAudioMonitor(int sampleRate, IWavePlayer output)
        {
            _output = output;
            _buffer = new LiveAudioBuffer(sampleRate);
            output.PlaybackStopped += (_, e) =>
            {
                if (e.Exception != null)
                {
                    Volatile.Write(ref _error, e.Exception.Message);
                    _buffer.Stop();
                }
            };
        }

        public static Task<LiveAudioMonitor> StartAsync(int sampleRate, double volume,
            CancellationToken token, Func<IWavePlayer> outputFactory = null)
        {
            return Task.Run(() =>
            {
                token.ThrowIfCancellationRequested();
                var output = outputFactory != null ? outputFactory()
                    : new WaveOutEvent { DeviceNumber = -1, DesiredLatency = 80, NumberOfBuffers = 2 };
                var monitor = new LiveAudioMonitor(sampleRate, output);
                try
                {
                    monitor.Volume = volume;
                    ISampleProvider resampled = new WdlResamplingSampleProvider(monitor._buffer, 48000);
                    output.Init(new SampleToWaveProvider16(new MutedOutput(resampled, monitor._buffer)));
                    token.ThrowIfCancellationRequested();
                    output.Play();
                    return monitor;
                }
                catch
                {
                    monitor._buffer.Stop();
                    output.Dispose();
                    throw;
                }
            }, token);
        }

        public void Append(ReadOnlySpan<double> channelOneMillivolts, double sensitivity)
            => _buffer.Append(channelOneMillivolts, sensitivity);

        // Mute and discard immediately; driver shutdown happens away from the acquisition/UI thread.
        public Task StopAsync()
        {
            _buffer.Stop();
            lock (_stopLock)
                return _stopTask ?? (_stopTask = Task.Run(() =>
                {
                    try { _output.Stop(); }
                    catch (Exception ex) { Volatile.Write(ref _error, ex.Message); }
                    finally
                    {
                        try { _output.Dispose(); }
                        catch (Exception ex) { Volatile.Write(ref _error, ex.Message); }
                    }
                }));
        }

        private sealed class MutedOutput : ISampleProvider
        {
            private readonly ISampleProvider _source;
            private readonly LiveAudioBuffer _gate;
            public MutedOutput(ISampleProvider source, LiveAudioBuffer gate) { _source = source; _gate = gate; }
            public WaveFormat WaveFormat => _source.WaveFormat;
            public int Read(float[] buffer, int offset, int count)
            {
                int read = _source.Read(buffer, offset, count);
                // Also gate AFTER resampling: its filter may still contain samples after Stop.
                if (_gate.Stopped) Array.Clear(buffer, offset, read);
                return read;
            }
        }
    }

    public sealed class LiveAudioBuffer : ISampleProvider
    {
        private readonly object _sync = new object();
        private readonly float[] _samples;
        private readonly double _dcCoefficient;
        private int _head, _count;
        private double _lastInput, _lastOutput;
        private double _volume = 0.3;
        private volatile bool _stopped;
        private long _droppedSamples;
        public WaveFormat WaveFormat { get; }
        public bool Stopped => _stopped;
        public long DroppedSamples { get { lock (_sync) return _droppedSamples; } }
        public int BufferedSamples { get { lock (_sync) return _count; } }
        public int Capacity => _samples.Length;
        public double Volume { set => Volatile.Write(ref _volume,
            double.IsNaN(value) || double.IsInfinity(value) ? 0 : Math.Max(0, Math.Min(1, value))); }

        public LiveAudioBuffer(int sampleRate)
        {
            if (sampleRate < 1000 || sampleRate > 192000) throw new ArgumentOutOfRangeException(nameof(sampleRate));
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, 1);
            _samples = new float[Math.Max(1, sampleRate / 10)]; // 100 ms maximum; never an unbounded backlog.
            _dcCoefficient = Math.Exp(-2 * Math.PI * 10 / sampleRate);
        }

        public void Append(ReadOnlySpan<double> values, double sensitivity)
        {
            lock (_sync)
            {
                if (_stopped) return;
                if (!(sensitivity > 0) || double.IsInfinity(sensitivity)) sensitivity = 1;
                // Hardware layout is planar: caller supplies ch1 only. Same mV/g conversion as the TDMS data.
                foreach (double value in values)
                {
                    double input = value / sensitivity;
                    if (double.IsNaN(input) || double.IsInfinity(input)) input = 0;
                    double filtered = _dcCoefficient * (_lastOutput + input - _lastInput);
                    _lastInput = input;
                    _lastOutput = filtered;
                    if (_count == _samples.Length)
                    {
                        _head = (_head + 1) % _samples.Length;
                        _count--;
                        _droppedSamples++;
                    }
                    _samples[(_head + _count) % _samples.Length] = (float)Math.Max(-1, Math.Min(1, filtered / 5.0));
                    _count++;
                }
            }
        }

        public int Read(float[] buffer, int offset, int count)
        {
            lock (_sync)
            {
                int available = _stopped ? 0 : Math.Min(count, _count);
                float volume = (float)Volatile.Read(ref _volume);
                for (int i = 0; i < available; i++)
                {
                    buffer[offset + i] = _samples[_head] * volume;
                    _head = (_head + 1) % _samples.Length;
                }
                _count -= available;
                Array.Clear(buffer, offset + available, count - available);
                return count; // Underrun is silence, not end-of-stream or a wait for the DAQ.
            }
        }

        public void Stop()
        {
            lock (_sync) { _stopped = true; _count = 0; _head = 0; }
        }
    }
}
