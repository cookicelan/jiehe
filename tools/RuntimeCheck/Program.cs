using System.Text.Json;
using Algocade.Workflow.Protocol;
using Google.Protobuf;
using Jiehe.Algocade.Core;
using Jiehe.Algocade.Core.Models;
using Jiehe.Algocade.Infrastructure.Algocade;
using Jiehe.Algocade.Infrastructure.Compatibility;
using Jiehe.Algocade.Infrastructure.Audio;
using Jiehe.Algocade.Infrastructure.Svm;

if (args.FirstOrDefault() == "--dual-probe")
{
    var client = new RealtimeAlgocadeClient(() => new GrpcRuntimeTransport(Path.Combine(AppContext.BaseDirectory, "AlgocadeProject"), production: true));
    client.Message += Console.WriteLine;
    var probeErrors = new List<Exception>();
    try
    {
        await client.ConnectAsync(); await Task.Delay(1500);
        if (!client.IsReady) throw new IOException("采集会话已结束，不能判为设备启动成功。");
    }
    catch (Exception ex) { probeErrors.Add(ex); }
    try { await client.DisconnectAsync(); } catch (Exception ex) { probeErrors.Add(ex); }
    if (probeErrors.Count > 0) { foreach (var error in probeErrors) Console.Error.WriteLine(error.GetBaseException().Message); return 1; }
    Console.WriteLine("PASS 双通道十端点握手、持续运行、停止清理；未触发产品采集。"); return 0;
}
if (args.FirstOrDefault() == "--audio-smoke")
{
    await using var audio = new WindowsAudioMonitor { Volume = 0 };
    audio.Select(StationId.A);
    for (int i = 0; i < 50; i++)
    {
        audio.Push(new(StationId.A, "synthetic", "", "audio", i * 1024, 51200,
            Enumerable.Range(0,1024).Select(n => .1 * Math.Sin(2 * Math.PI * 1000 * (i * 1024 + n) / 51200)).ToArray(), false, false, false, "g"));
        await Task.Delay(20);
    }
    audio.Select(null);
    if (audio.Error is not null) { Console.Error.WriteLine(audio.Error); return 1; }
    Console.WriteLine("PASS Windows 默认音频输出静音启停；未验证真实听感。"); return 0;
}
if (args.FirstOrDefault() == "--svm-smoke")
{
    var python = args.Length > 1 ? args[1] : "python";
    await using var service = new SvmInferenceService(python, Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "SvmRuntime")));
    var forward = Enumerable.Range(0,153600).Select(n => .12 * Math.Sin(2 * Math.PI * 800 * n / 51200)).ToArray();
    var reverse = Enumerable.Range(0,153600).Select(n => .10 * Math.Sin(2 * Math.PI * 950 * n / 51200)).ToArray();
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
    var result = await service.InferAsync(forward, reverse, 51200, timeout.Token);
    Console.WriteLine("PASS C# 常驻 Python SVM 内存输入：" + JsonSerializer.Serialize(result)); return 0;
}

// Explicit diagnostic commands; never used as a production data fallback.
if (args.Length == 0 || args[0] is not ("--probe" or "--capture" or "--write-fixture"))
{
    Console.WriteLine("--probe: 真实运行启动/停止（不发送采集触发）; --capture: 真实双向采集（外部准备电机）; --write-fixture <path>: 写合成格式验证数据");
    return 2;
}
if (args[0] == "--write-fixture")
{
    if (args.Length != 2) return 2;
    using var archive = new CaptureArchive(args[1], "synthetic-format-validation", MotorDirection.Forward, "fixture-run");
    long seq = 0;
    foreach (var endpoint in WorkflowContract.Endpoints)
    {
        var update = new DataUpdate
        {
            RunId = "fixture-run", EndpointId = endpoint, GenerationId = "generation-1", Sequence = ++seq,
            Scope = new Scope { Id = "fixture-scope", Kind = "capture", Starts = true, Ends = true }, Mode = UpdateMode.Replace
        };
        if (endpoint == WorkflowContract.Signal)
        {
            update.DataDescriptor = new DataDescriptor { Shape = "signal" };
            update.Signal = new SignalBatch { SampleRateHz = 2, StartTimeSeconds = 1.5, Measurement = new Measurement { Unit = "g" } };
            update.Signal.Samples.Add([1.0, -2.0, 3.0, -4.0, 5.0, -6.0]);
        }
        else if (endpoint == WorkflowContract.Passed) update.Scalar = new Scalar { Boolean = false };
        else
        {
            update.DataDescriptor = new DataDescriptor { Shape = "image" };
            update.Image = new Image { Width = 2, Height = 2, Stride = 12, PixelFormat = "Rgba32",
                Pixels = ByteString.CopyFrom([255,0,0,255, 0,255,0,255, 99,99,99,99, 0,0,255,255, 255,255,255,255, 88,88,88,88]) };
        }
        archive.Accept(update);
    }
    Console.WriteLine((await archive.Completion).Directory);
    return 0;
}

var session = new WorkflowSession(new GrpcRuntimeTransport(Path.Combine(AppContext.BaseDirectory, "AlgocadeProject")));
session.Message += Console.WriteLine;
var failures = new List<Exception>();
try
{
    await session.StartAsync();
    Console.WriteLine("真实握手、Prepare、四端点 ready、Start 通过。");
    if (args[0] == "--capture")
    {
        var runner = new CycleRunner(session); runner.Progress += Console.WriteLine;
        var result = await runner.RunAsync("现场联调_" + DateTime.Now.ToString("yyyyMMddHHmmss"), TimeSpan.FromSeconds(10),
            Path.Combine(AppContext.BaseDirectory, "results"), CancellationToken.None);
        Console.WriteLine(JsonSerializer.Serialize(result));
    }
    else await Task.Delay(1000);
}
catch (Exception ex) { failures.Add(ex); }
try { await session.CloseAsync(); }
catch (Exception ex) { failures.Add(ex); }
if (failures.Count > 0)
{
    foreach (var error in failures.SelectMany(ex => ex is AggregateException a ? a.Flatten().InnerExceptions : new[] { ex }.AsEnumerable()).Select(x => x.Message).Distinct())
        Console.Error.WriteLine(error);
    return 1;
}
Console.WriteLine("Stop、终态/订阅排空、Release 及进程退出通过。");
return 0;
