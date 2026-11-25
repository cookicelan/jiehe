using System.Text.Json;
using Algocade.Workflow.Protocol;
using Google.Protobuf;
using Jiehe.Algocade.Core;
using Jiehe.Algocade.Core.Models;
using Jiehe.Algocade.Infrastructure.Algocade;
using Jiehe.Algocade.Infrastructure.Compatibility;
using Jiehe.Algocade.Infrastructure.Audio;
using Jiehe.Algocade.Infrastructure.Svm;
using Jiehe.Algocade.Core.Services;
using Jiehe.Algocade.Infrastructure.Motion;

if (args.FirstOrDefault() == "--box-contract-probe") return await DetectionBoxProbe.RunAsync(args);
if (args.FirstOrDefault() == "--native-box-archive-check") return await DetectionBoxProbe.ArchiveAsync(args);
if (args.FirstOrDefault() == "--redraw-box-probe") return await DetectionBoxProbe.RedrawAsync(args);

if (args.FirstOrDefault() == "--split-native-check")
{
    using var plan = JsonDocument.Parse(await File.ReadAllTextAsync(args[1]));
    var data = plan.RootElement;
    var captures = data.GetProperty("captures").EnumerateArray().Select(item =>
    {
        byte[] bytes = Convert.FromBase64String(item.GetProperty("waveform").GetString()!);
        var samples = new double[bytes.Length / sizeof(double)];
        Buffer.BlockCopy(bytes, 0, samples, 0, bytes.Length);
        return new CaptureResult(Enum.Parse<MotorDirection>(item.GetProperty("direction").GetString()!),
            data.GetProperty("run_id").GetString()!, item.GetProperty("scope_id").GetString()!, true,
            "", "", item.GetProperty("directory").GetString()!, samples.Length, 51200)
            { CalibratedSamples = samples, Unit = "g" };
    }).ToArray();
    await NativeCapturePublisher.PublishAsync(data.GetProperty("root").GetString()!,
        data.GetProperty("manifest").GetString()!, data.GetProperty("run_id").GetString()!,
        WorkflowProfile.For(data.GetProperty("station").GetString() == "A" ? StationId.A : StationId.B), captures);
    Console.WriteLine("PASS 原生文件按Scope切分并提交方向归档。");
    return 0;
}

if(args.FirstOrDefault()=="--motion-sdk-check")
{
    try {ZMotionController.EnsureNativeLoaded();Console.WriteLine("PASS 运动卡x64厂家DLL加载；未连接设备，未写入IO。");return 0;}
    catch(Exception ex){Console.Error.WriteLine(ex);return 1;}
}

if (args.FirstOrDefault() is "--bench-probe" or "--bench-capture" or "--bench-listen-probe" or "--native-archive-probe")
{
    bool captureRequested = args[0] is "--bench-capture" or "--native-archive-probe";
    bool listenRequested=args[0]=="--bench-listen-probe";
    var profile = args.Length > 1 && args[1] == "right" ? WorkflowProfile.Right : WorkflowProfile.Left;
    var root = Path.Combine(AppContext.BaseDirectory, "bench-probe-results");
    var project = Path.Combine(AppContext.BaseDirectory, "AlgocadeProject");
    var nativeRoot = Path.Combine(project, "result");
    bool nativeArchive = args[0] == "--native-archive-probe";
    var client = new BenchClient(project, root, profile, nativeArchiveRoot: nativeArchive ? nativeRoot : null);
    client.Message += Console.WriteLine;
    var benchFailures = new List<Exception>();
    try
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await client.ConnectAsync(timeout.Token);
        var probeTime = System.Diagnostics.Stopwatch.StartNew();
        while (probeTime.Elapsed < TimeSpan.FromSeconds(12) && client.IsReady && client.Diagnostics.Snapshot().Batches == 0) await Task.Delay(100);
        if (!client.IsReady || client.Diagnostics.Snapshot().Batches == 0)
            throw new IOException("未收到真实连续波形，不能判为采集成功。");
        if(listenRequested)
        {
            await Task.Delay(2000,timeout.Token);
            if(!client.IsReady||client.Error is not null)throw new IOException("真实连续数据检查未通过："+client.Error);
            Console.WriteLine("预备阶段不启用播放；本探测只检查数据，不验证音频。要验证正式三秒采集中的播放回调，请显式使用 --bench-capture。");
        }
        Console.WriteLine("连续信号："+JsonSerializer.Serialize(client.LiveSignal));
        Console.WriteLine(client.Preview().Samples.Length==0?"正式采集尚未触发，时域图保持空白。":"显示范围：±"+LiveWaveformPreview.DisplayRange(client.Preview().Samples).ToString("G5")+"g；时间窗口="+client.Preview().DurationSeconds.ToString("F3")+"秒");
        if (captureRequested)
        {
            client.Listen(true, 0); // Exercise the real output callback under native inference/save load without sound.
            var result = await client.CaptureAsync("本机接口联调_" + DateTime.Now.ToString("yyyyMMdd_HHmmss"), MotorDirection.Forward, timeout.Token);
            if (nativeArchive) await client.CaptureAsync("原生归档验证", MotorDirection.Reverse, timeout.Token);
            Console.WriteLine("采集目录：" + result.Directory);
            Console.WriteLine(JsonSerializer.Serialize(client.LastTiming));
            client.Listen(false, 0);
            if (client.Diagnostics.Snapshot().AudioReads == 0) throw new IOException("采集期间未观察到实际音频输出供数回调。");
            Console.WriteLine("静音输出诊断：" + JsonSerializer.Serialize(client.Diagnostics.Snapshot()));
        }
    }
    catch (Exception ex) { benchFailures.Add(ex); }
    try { await client.DisposeAsync(); } catch (Exception ex) { benchFailures.Add(ex); }
    Console.WriteLine("诊断目录：" + client.DiagnosticDirectory);
    if (benchFailures.Count > 0)
    {
        foreach (var error in benchFailures.SelectMany(e => e is AggregateException a ? a.Flatten().InnerExceptions : new[] { e }.AsEnumerable()).Select(e => e.Message).Distinct()) Console.Error.WriteLine(error);
        return 1;
    }
    Console.WriteLine("PASS " + profile.Title + (captureRequested ? "真实Runtime三秒采集、图片和TDMS收尾；未控制机构，未验证物理信号来源。" : "真实连续波形、五端点订阅和停止清理；未触发产品采集/机构，未验证播放。"));return 0;
}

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
    var diagnostics = new BenchDiagnostics();
    await using var audio = new WindowsAudioMonitor(diagnostics) { Volume = 0 };
    audio.Select(StationId.A);
    for (int i = 0; i < 50; i++)
    {
        audio.Push(new(StationId.A, "synthetic", "", "audio", i * 1024, 51200,
            Enumerable.Range(0,1024).Select(n => .1 * Math.Sin(2 * Math.PI * 1000 * (i * 1024 + n) / 51200)).ToArray(), false, false, false, "g"));
        await Task.Delay(20);
    }
    audio.Select(null);
    if (audio.Error is not null) { Console.Error.WriteLine(audio.Error); return 1; }
    var audioStats = diagnostics.Snapshot();
    if (audioStats.AudioReads == 0) { Console.Error.WriteLine("未观察到实际输出供数回调。"); return 1; }
    Console.WriteLine(JsonSerializer.Serialize(audioStats));
    Console.WriteLine("PASS Windows 默认音频输出静音启停；未验证真实听感。"); return 0;
}
if (args.FirstOrDefault() == "--svm-smoke")
{
    var python = args.Length > 1 ? args[1] : null;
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
    if (args.Length is < 2 or > 3) return 2;
    WorkflowProfile? fixtureProfile = args.Length == 3 ? (args[2] == "right" ? WorkflowProfile.Right : WorkflowProfile.Left) : null;
    using var archive = new CaptureArchive(args[1], "synthetic-format-validation", MotorDirection.Forward, "fixture-run", fixtureProfile);
    long seq = 0;
    foreach (var endpoint in fixtureProfile?.CaptureEndpoints ?? WorkflowContract.Endpoints)
    {
        var update = new DataUpdate
        {
            RunId = "fixture-run", EndpointId = endpoint, GenerationId = "generation-1", Sequence = ++seq,
            Scope = new Scope { Id = "fixture-scope", Kind = "capture", Starts = true, Ends = true }, Mode = UpdateMode.Replace
        };
        if (endpoint == (fixtureProfile?.Signal ?? WorkflowContract.Signal))
        {
            update.DataDescriptor = new DataDescriptor { Shape = "signal" };
            update.Signal = new SignalBatch { SampleRateHz = 2, StartTimeSeconds = 1.5, Measurement = new Measurement { Unit = "g" } };
            update.Signal.Samples.Add([1.0, -2.0, 3.0, -4.0, 5.0, -6.0]);
        }
        else if (endpoint == (fixtureProfile?.Prediction ?? WorkflowContract.Passed)) update.Scalar = new Scalar { Boolean = false };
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
