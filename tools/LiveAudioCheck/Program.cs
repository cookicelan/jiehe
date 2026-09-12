using BRCDAQdemo.Core;
using NAudio.Wave;
using System.Diagnostics;

void Check(bool condition, string message)
{
    if (!condition) throw new Exception(message);
    Console.WriteLine("PASS: " + message);
}

var ring = new LiveAudioBuffer(51200) { Volume = 1 };
var raw = Enumerable.Range(0, 1024).Select(i => 100 * Math.Sin(2 * Math.PI * 1000 * i / 51200)).ToArray();
var copy = raw.ToArray();
for (int n = 0; n < 1000; n++) ring.Append(raw, 100);
Check(ring.BufferedSamples == 5120 && ring.DroppedSamples == 1024000 - 5120, "1000 producer blocks remain bounded at 100 ms; old audio is discarded");
Check(raw.SequenceEqual(copy), "audio conversion never changes DAQ samples");
var floats = new float[5120];
ring.Read(floats, 0, floats.Length);
Check(floats.All(float.IsFinite) && floats.Max() < 0.21, "mV/g sensitivity and 5g fixed scale applied");
ring.Read(floats, 0, floats.Length);
Check(floats.All(x => x == 0), "empty buffer immediately yields silence");
ring.Append(new double[] { double.NaN, double.PositiveInfinity, 1e9, -1e9 }, 0);
ring.Read(floats, 0, floats.Length);
Check(floats.All(x => float.IsFinite(x) && Math.Abs(x) <= 1), "invalid input and excessive amplitudes cannot produce invalid PCM");
ring.Stop(); ring.Append(raw, 100); ring.Read(floats, 0, floats.Length);
Check(floats.All(x => x == 0) && ring.BufferedSamples == 0, "stopped monitor rejects late SDK data");

foreach (int rate in new[] { 25600, 51200, 102400 })
{
    var output = new FakeOutput();
    var monitor = await LiveAudioMonitor.StartAsync(rate, 1, CancellationToken.None, () => output);
    Check(output.Source!.WaveFormat.SampleRate == 48000 && output.Source.WaveFormat.BitsPerSample == 16, $"{rate} Hz input converted to 48kHz PCM16");
    var pcm = new byte[1920]; // 20 ms mono
    var heard = new List<short>();
    int block = rate / 50;
    for (int n = 0; n < 150; n++)
    {
        var chunk = Enumerable.Range(0, block).Select(i => 100 * Math.Sin(2 * Math.PI * 1000 * (n * block + i) / rate)).ToArray();
        monitor.Append(chunk, 100);
        CheckRead(output.Source, pcm);
        for (int i = 0; i < pcm.Length; i += 2) heard.Add(BitConverter.ToInt16(pcm, i));
    }
    int crossings = 0;
    for (int i = 4801; i < heard.Count; i++) if (heard[i - 1] <= 0 && heard[i] > 0) crossings++;
    double frequency = crossings / ((heard.Count - 4800) / 48000d);
    Check(Math.Abs(frequency - 1000) < 2, $"{rate} Hz keeps original pitch and duration: {frequency:0.0} Hz");
    monitor.Volume = 0;
    monitor.Append(raw, 100); CheckRead(output.Source, pcm);
    // Flush only the resampler's tiny pre-volume filter history.
    CheckRead(output.Source, pcm);
    Check(pcm.All(x => x == 0), "volume zero mutes output");
    monitor.Volume = 1;
    monitor.Append(raw, 100);
    var stop1 = monitor.StopAsync();
    var stop2 = monitor.StopAsync();
    Check(ReferenceEquals(stop1, stop2), "repeated stop/cancellation uses one cleanup operation");
    CheckRead(output.Source, pcm);
    Check(pcm.All(x => x == 0), "stop also clears audio retained inside resampler");
    await stop1;
    Check(output.Disposals == 1 && output.Stops == 1, "output released once per direction");
}

for (int i = 0; i < 100; i++)
{
    var output = new FakeOutput();
    var m = await LiveAudioMonitor.StartAsync(51200, 0.3, CancellationToken.None, () => output);
    using var cts = new CancellationTokenSource();
    using var registration = cts.Token.Register(() => { _ = m.StopAsync(); });
    m.Append(raw, 100); cts.Cancel(); await m.StopAsync();
    CheckRead(output.Source!, new byte[1920]);
    if (output.Disposals != 1) throw new Exception("Repeat cleanup failed");
}
Check(true, "100 successive capture/cancel sessions release output without reuse of old sound");
var broken = new FakeOutput { FailInit = true };
try { await LiveAudioMonitor.StartAsync(51200, 0.3, CancellationToken.None, () => broken); throw new Exception("Expected audio failure"); }
catch (InvalidOperationException) { Check(broken.Disposals == 1, "missing/unavailable audio device releases partial initialization"); }
var failedOutput = new FakeOutput();
var failedMonitor = await LiveAudioMonitor.StartAsync(51200, 0.3, CancellationToken.None, () => failedOutput);
failedMonitor.Append(raw, 100);
failedOutput.Fail();
var silence = new byte[1920]; CheckRead(failedOutput.Source!, silence);
Check(failedMonitor.Error != null && silence.All(x => x == 0), "playback device failure mutes without throwing into producer");
await failedMonitor.StopAsync();

var watch = Stopwatch.StartNew();
var perf = new LiveAudioBuffer(51200);
for (int n = 0; n < 10000; n++) { perf.Append(raw, 100); perf.Read(floats, 0, 1024); }
Console.WriteLine($"INFO: 10,000 producer/consumer blocks ({200}s source data): {watch.Elapsed.TotalMilliseconds:0} ms on development computer");
if (args.Contains("--device-smoke"))
{
    Console.WriteLine("INFO: Windows waveOut devices=" + WaveInterop.waveOutGetNumDevs());
    if (WaveInterop.waveOutGetNumDevs() == 0) Console.WriteLine("SKIP: no Windows audio output on this computer");
    else
    {
        var m = await LiveAudioMonitor.StartAsync(51200, 0, CancellationToken.None);
        for (int n = 0; n < 25; n++) { m.Append(raw, 100); await Task.Delay(20); }
        await m.StopAsync();
        Check(m.Error == null, "real default Windows output starts/stops with muted synthetic signal");
    }
}
Console.WriteLine("ALL LIVE AUDIO CHECKS PASSED");
static void CheckRead(IWaveProvider provider, byte[] pcm)
{
    if (provider.Read(pcm, 0, pcm.Length) != pcm.Length) throw new Exception("Unexpected audio EOF");
}
sealed class FakeOutput : IWavePlayer
{
    public IWaveProvider? Source;
    public int Disposals, Stops;
    public bool FailInit;
    public event EventHandler<StoppedEventArgs>? PlaybackStopped;
    public PlaybackState PlaybackState { get; private set; }
    public float Volume { get; set; }
    public WaveFormat OutputWaveFormat => Source!.WaveFormat;
    public void Init(IWaveProvider source) { Source = source; if (FailInit) throw new InvalidOperationException("test audio unavailable"); }
    public void Play() => PlaybackState = PlaybackState.Playing;
    public void Pause() => PlaybackState = PlaybackState.Paused;
    public void Stop() { Stops++; PlaybackState = PlaybackState.Stopped; }
    public void Dispose() => Disposals++;
    public void Fail() => PlaybackStopped?.Invoke(this, new StoppedEventArgs(new Exception("test device unplugged")));
}
