using BRCDAQdemo.Core;

void Check(bool condition, string message)
{
    if (!condition) throw new Exception(message);
    Console.WriteLine("PASS: " + message);
}
foreach (int count in new[] { 0, 1, 2, 2047, 2048, 2049, 25600, 153600, 3072000 })
{
    var raw = Enumerable.Range(0, count).Select(i => 100 * Math.Sin(i * .137)).ToArray();
    // Isolated positive/negative impulses deliberately fall between the old fixed-step samples.
    if (count > 100) { raw[31] = 999; raw[count - 17] = -789; }
    var original = raw.ToArray();
    var data = WaveformDisplayData.Create(raw, 51200, 100, false);
    Check(raw.SequenceEqual(original), $"{count}: original acquisition samples unchanged");
    Check(data.Values.Length <= 2048 && data.Values.Length == data.Times.Length, $"{count}: bounded paired coordinates");
    if (count == 0) continue;
    Check(data.Times[0] == 0 && data.Times[^1] == (count - 1) / 51200d, $"{count}: exact start/end times");
    Check(data.Times.Zip(data.Times.Skip(1)).All(p => p.First < p.Second), $"{count}: strictly increasing original timestamps");
    Check(Math.Abs(data.Values.Max() - raw.Max() / 100) < 1e-10
        && Math.Abs(data.Values.Min() - raw.Min() / 100) < 1e-10, $"{count}: positive/negative peaks survive reduction");
    Check(Math.Abs(data.PeakToPeak - (raw.Max() - raw.Min()) / 100) < 1e-10
        && Math.Abs(data.Average - raw.Average() / 100) < 1e-10, $"{count}: legend statistics use all samples");
    for (int i = 0; i < data.Times.Length; i++)
        if (Math.Abs(data.Values[i] - raw[(int)Math.Round(data.Times[i] * 51200)] / 100) > 1e-10)
            throw new Exception("Envelope sample has incorrect time/value pairing");
    var scaled = raw.Select(v => v / 100).ToArray();
    var scaledData = WaveformDisplayData.Create(scaled, 51200, 100, true);
    Check(data.Times.SequenceEqual(scaledData.Times)
        && data.Values.Zip(scaledData.Values).All(p => Math.Abs(p.First - p.Second) < 1e-10), $"{count}: pre-scaled g values are not scaled twice");
}
var flat = WaveformDisplayData.Create(Enumerable.Repeat(2d, 153600).ToArray(), 51200, 0, false);
Check(flat.PeakToPeak == 0 && flat.Average == 2 && flat.Values.All(v => v == 2), "flat signal and invalid sensitivity fallback");
Console.WriteLine("ALL WAVEFORM DISPLAY CHECKS PASSED");
