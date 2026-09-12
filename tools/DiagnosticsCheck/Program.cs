using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;
using BRCDAQdemo.Core;

static void Check(bool condition, string message)
{
    if (!condition) throw new Exception(message);
    Console.WriteLine("PASS: " + message);
}

File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "diagnostics.enabled"), "offline test");
Check(AcquisitionDiagnostics.Enabled, "diagnostics enabled by marker without hardware");

var context = new QueuedContext();
SynchronizationContext.SetSynchronizationContext(context);
Task<int> delayed = AcquisitionDiagnostics.RunAsync("test.delayed_ui", () => 153600, CancellationToken.None);
Check(context.Posted.Wait(5000), "worker completed and queued the UI continuation");
Thread.Sleep(160);
context.Pump();
Check(delayed.GetAwaiter().GetResult() == 153600, "read result preserved after delayed UI continuation");
SynchronizationContext.SetSynchronizationContext(null);

var expected = new IOException("原始读取错误", new InvalidOperationException("内部原因"));
try
{
    await AcquisitionDiagnostics.RunAsync("test.failure", () => { throw expected; }, CancellationToken.None);
    throw new Exception("missing read error");
}
catch (IOException actual) { Check(ReferenceEquals(expected, actual), "original exception and inner error preserved"); }

using var cancellation = new CancellationTokenSource();
cancellation.Cancel();
bool invoked = false;
try
{
    await AcquisitionDiagnostics.RunAsync("test.cancel", () => { invoked = true; }, cancellation.Token);
    throw new Exception("missing cancellation");
}
catch (OperationCanceledException) { Check(!invoked, "cancelled operation never runs"); }

// Concurrent diagnostic producers must not lose ordinary-volume records.
Parallel.For(0, 500, i => AcquisitionDiagnostics.Event("test.concurrent", "n=" + i));
AcquisitionDiagnostics.Flush();
string log = string.Join("\n", Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "logs", "diagnostics"))
    .Select(File.ReadAllText));
var resume = Regex.Match(log, @"test.delayed_ui.resumed[^\n]*context_resume_ms=([0-9.]+)");
Check(resume.Success && double.Parse(resume.Groups[1].Value, CultureInfo.InvariantCulture) >= 100,
    "telemetry distinguishes UI scheduling delay from device-call time");
Check(log.Contains("test.failure.error") && log.Contains("原始读取错误") && log.Contains("内部原因")
    && log.Contains("\\n"), "full exception chain and multiline stack retained");
Check(Regex.Matches(log, @"\ttest.concurrent\t").Count >= 500, "concurrent telemetry persisted");
Console.WriteLine("ALL DIAGNOSTIC CHECKS PASSED");

sealed class QueuedContext : SynchronizationContext
{
    private readonly ConcurrentQueue<(SendOrPostCallback, object?)> _pending = new();
    public readonly ManualResetEventSlim Posted = new();
    public override void Post(SendOrPostCallback callback, object? state)
    {
        _pending.Enqueue((callback, state));
        Posted.Set();
    }
    public void Pump()
    {
        while (_pending.TryDequeue(out var item)) item.Item1(item.Item2);
    }
}
