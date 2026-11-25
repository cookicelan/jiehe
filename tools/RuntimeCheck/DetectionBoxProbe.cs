using System.Text.Json;
using Algocade.Workflow.Protocol;
using Google.Protobuf;
using Jiehe.Algocade.Core.Models;
using Jiehe.Algocade.Core;
using Jiehe.Algocade.Infrastructure.Algocade;
using Jiehe.Algocade.Infrastructure.Compatibility;
using Jiehe.Algocade.Core.Services;

internal static class DetectionBoxProbe
{
    public static async Task<int> RedrawAsync(string[] args)
    {
        if (args.Length != 3) throw new ArgumentException("--redraw-box-probe <探测目录> <重绘输出目录>");
        string input = Path.GetFullPath(args[1]), output = Path.GetFullPath(args[2]); Directory.CreateDirectory(output);
        using var probe = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(input,"probe.json")));
        var station = (StationId)probe.RootElement.GetProperty("station").GetInt32(); var p = WorkflowProfile.CurrentDetectionExport(station);
        var frames = File.ReadLines(Path.Combine(input,"updates.jsonl")).Select(line =>
        {
            using var row = JsonDocument.Parse(line); return JsonParser.Default.Parse<DataUpdate>(row.RootElement.GetProperty("update").GetRawText());
        }).ToArray();
        int processed = 0, nonempty = 0;
        foreach(var frame in frames.Where(f=>f.EndpointId==p.BoxOutput!.EndpointId&&f.Scalar?.ValueCase==Scalar.ValueOneofCase.Text))
        {
            var original = frames.Single(f=>f.EndpointId==p.Original&&f.RunId==frame.RunId&&f.Scope?.Id==frame.Scope?.Id&&f.Image is not null);
            var payload = new JsonDetectionBoxDecoder().Decode(frame,p.BoxOutput!);
            var review = DetectionReviewer.Evaluate(payload.Boxes,payload.Coordinates,original.Image.Width,original.Image.Height,null,new(),true);
            string source = Path.Combine(input,$"original_{original.Sequence}.png");
            string stem = "capture_" + frame.Sequence;
            DetectionOverlayRenderer.Write(source,Path.Combine(output,stem+".png"),review);
            await File.WriteAllTextAsync(Path.Combine(output,stem+".json"),JsonSerializer.Serialize(new { frame.RunId,frame.Scope,channel=p.Channel,
                rawPayload=frame.Scalar.Text,rawBoxes=payload.Boxes,review },JsonDetectionBoxDecoder.JsonOptions));
            if(payload.Boxes.Length>0)nonempty++;processed++;
        }
        Console.WriteLine($"PASS 按Run/Scope配对重绘{processed}张，{nonempty}张有框、{processed-nonempty}张空框；未作二次判定验收。");return 0;
    }
    public static async Task<int> ArchiveAsync(string[] args)
    {
        if (args.Length != 4) throw new ArgumentException("--native-box-archive-check <项目目录> <left|right> <输出目录>");
        var station = args[2] switch { "left" => StationId.A, "right" => StationId.B, _ => throw new ArgumentException("工位须为left或right") };
        string project = Path.GetFullPath(args[1]), output = Path.GetFullPath(args[3]);
        var profile = DetectionPipelineConfiguration.Resolve(project, WorkflowProfile.CurrentDetectionExport(station));
        if(profile.BoxOutput is {} detectionOutput) profile = profile with { BoxOutput = detectionOutput with { Rules = new DetectionSettings().ToRules() } };
        await using var client = new BenchClient(project, output, profile, nativeArchiveRoot: Path.Combine(output,"native-staging"));
        client.Message += Console.WriteLine;
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(70));
        await client.ConnectAsync(budget.Token);
        var captures = new List<CaptureResult>();
        foreach (var direction in new[] { MotorDirection.Forward, MotorDirection.Reverse })
        {
            var result = await client.CaptureAsync("OK_接口验证_未指定系列_未指定产线_" + DateTime.Now.ToString("yyyyMMdd_HHmmss"), direction, budget.Token);
            captures.Add(result);
            if (result.Samples != 153600 || result.SampleRate != 51200 || result.Detection?.SecondaryApplied != true || !File.Exists(result.DetectionJson) || !File.Exists(result.OverlayImage))
                throw new InvalidDataException("实际波形、框JSON或重绘图检查失败。");
        }
        await client.DisposeAsync();
        foreach (var capture in captures)
        {
            string tdms = NativeTdmsSplitter.DataFile(capture);
            if (!File.Exists(tdms) || Path.ChangeExtension(tdms,".json") != capture.DetectionJson)
                throw new InvalidDataException("原生TDMS与检测框JSON未同名归档。");
            Console.WriteLine("归档验证通过：" + tdms);
        }
        Console.WriteLine($"PASS {station}/{profile.Channel} 实际正反转各3秒、框JSON、重绘PNG及原生TDMS归档；方向仅作标签，未控制机构和电机。");
        return 0;
    }
    public static async Task<int> RunAsync(string[] args)
    {
        if (args.Length is < 4 or > 6) throw new ArgumentException("--box-contract-probe <项目目录> <left|right> <输出目录> [准备秒数] [轮数]");
        int prepareSeconds = args.Length >= 5 && int.TryParse(args[4], out int seconds) && seconds is >= 0 and <= 30 ? seconds : args.Length == 4 ? 0 : throw new ArgumentException("准备时间须为0–30秒");
        int captureCount = args.Length == 6 && int.TryParse(args[5], out int rounds) && rounds is >= 1 and <= 10 ? rounds : args.Length < 6 ? 1 : throw new ArgumentException("探测轮数须为1–10轮");
        var station = args[2] switch { "left" => StationId.A, "right" => StationId.B, _ => throw new ArgumentException("工位须为left或right") };
        var legacy = WorkflowProfile.For(station);
        string project = Path.GetFullPath(args[1]), output = Path.GetFullPath(args[3]);
        using var contract = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(project, Path.ChangeExtension(legacy.Workflow, ".contract.json"))));
        var root = contract.RootElement;
        var profile = legacy with { Hash = root.GetProperty("contract_hash").GetString()! };
        Console.WriteLine($"本轮工位={station}，物理采集通道={profile.Channel}/AI{(station == StationId.A ? 0 : 1)}");
        var methods = root.GetProperty("observations").EnumerateArray().ToDictionary(o => o.GetProperty("endpoint_id").GetString()!,
            o => "/" + root.GetProperty("runtime_service").GetString() + "/" + o.GetProperty("rpc_method").GetString());
        var boxEndpoint = root.GetProperty("observations").EnumerateArray().Single(o => o.GetProperty("declared_type").GetString() == "scoped-string").GetProperty("endpoint_id").GetString()!;
        foreach (var endpoint in new[] { profile.Signal, profile.Original, profile.Continuous })
            if (!methods.ContainsKey(endpoint)) throw new InvalidDataException("实际导出缺少本工位信号或原图端点：" + endpoint);
        Directory.CreateDirectory(output);
        var updates = new List<DataUpdate>(); var ended = new HashSet<string>(); string? scopeId = null;
        var peaks = new Dictionary<string,double>();
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); var gate = new object();
        void Observe(DataUpdate update)
        {
            if (update.Scope is not { Kind: "capture" } scope) return;
            lock (gate)
            {
                scopeId ??= scope.Id;
                if (scope.Id != scopeId) throw new InvalidDataException("探测仅触发一次，拒绝另一Scope。");
                updates.Add(update.Clone());
                if (update.Signal is {} signal && signal.Samples.Count > 0)
                    peaks[scope.Id] = Math.Max(peaks.GetValueOrDefault(scope.Id), signal.Samples.Max(Math.Abs));
                if (scope.Ends) ended.Add(update.EndpointId);
                if (new[] { profile.Signal, profile.Original, boxEndpoint }.All(ended.Contains)) completed.TrySetResult();
            }
        }
        var transport = new GrpcRuntimeTransport(project, profile: profile, observationMethods: methods);
        var session = new WorkflowSession(transport, Observe);
        session.Message += Console.WriteLine;
        var failures = new List<Exception>();
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(70 + prepareSeconds));
            await session.StartAsync().WaitAsync(timeout.Token);
            for (int i = prepareSeconds; i > 0; i--) { Console.WriteLine($"{i}秒后开始3秒采集…"); await Task.Delay(1000, timeout.Token); }
            for (int round = 1; round <= captureCount; round++)
            {
                lock (gate) { scopeId = null; ended.Clear(); completed = new(TaskCreationOptions.RunContinuationsAsynchronously); }
                Console.WriteLine($"开始第{round}/{captureCount}轮，采集3秒");
                await session.TriggerWindowAsync(timeout.Token);
                var first = await Task.WhenAny(completed.Task, session.Completion).WaitAsync(timeout.Token);
                if (first != completed.Task) { await session.Completion; throw new IOException("采集输出尚未完成，运行已退出。"); }
                await completed.Task;
                lock (gate) Console.WriteLine($"第{round}轮信号峰值：{peaks.GetValueOrDefault(scopeId!):G6}g");
            }
        }
        catch (Exception ex) { failures.Add(ex); }
        finally
        {
            try { await session.CloseAsync(); } catch (Exception ex) { failures.Add(ex); }
            DataUpdate[] received; lock (gate) received = updates.ToArray();
            if (completed.Task.IsCompletedSuccessfully && !received.Any(u => u.EndpointId == boxEndpoint && u.Scalar?.ValueCase == Scalar.ValueOneofCase.Text))
                failures.Add(new InvalidDataException("框端点已结束，但未返回字符串载荷。"));
            var metadata = new List<string>();
            foreach (var update in received)
            {
                if (update.EndpointId == boxEndpoint && update.Scalar?.ValueCase == Scalar.ValueOneofCase.Text)
                {
                    string name = $"boxes_{update.Sequence}.json";
                    await File.WriteAllTextAsync(Path.Combine(output, name), update.Scalar.Text);
                    Console.WriteLine("检测框原始字符串：" + update.Scalar.Text);
                }
                if (update.Image is not null) { ImageFile.WritePng(update.Image, Path.Combine(output, $"original_{update.Sequence}.png")); update.Image.Pixels = ByteString.Empty; }
                int? sampleCount = update.Signal?.Samples.Count;
                update.Signal?.Samples.Clear();
                using var header = JsonDocument.Parse(JsonFormatter.Default.Format(update));
                metadata.Add(JsonSerializer.Serialize(new { sampleCount, update = header.RootElement }));
            }
            await File.WriteAllLinesAsync(Path.Combine(output, "updates.jsonl"), metadata);
            await File.WriteAllTextAsync(Path.Combine(output, "probe.json"), JsonSerializer.Serialize(new { station, profile.Hash, scopeId,
                boxEndpoint, peaks, captureCount, completed = completed.Task.IsCompletedSuccessfully && failures.Count == 0, errors = failures.Select(e=>e.ToString()) }, new JsonSerializerOptions { WriteIndented = true }));
        }
        if (failures.Count > 0) { foreach(var ex in failures)Console.Error.WriteLine(ex); return 1; }
        Console.WriteLine("PASS 实际三秒采集的原图及检测框输出已保存：" + output); return 0;
    }
}
