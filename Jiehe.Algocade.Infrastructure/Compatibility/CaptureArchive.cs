using System.Text;
using System.Text.Json;
using Algocade.Workflow.Protocol;
using Google.Protobuf;
using SkiaSharp;
using ProtoImage = Algocade.Workflow.Protocol.Image;
using Jiehe.Algocade.Core;
using Jiehe.Algocade.Core.Models;
using Jiehe.Algocade.Core.Services;
using Jiehe.Algocade.Infrastructure.Algocade;

namespace Jiehe.Algocade.Infrastructure.Compatibility;

public static class ImageFile
{
    public static void WritePng(ProtoImage image, string path)
    {
        if (image.Width <= 0 || image.Height <= 0 || image.Width > 16384 || image.Height > 16384 ||
            image.Stride < (long)image.Width * 4 || image.Pixels.Length != (long)image.Stride * image.Height)
            throw new InvalidDataException("图片尺寸、行距或像素长度不合法。");
        var color = image.PixelFormat switch
        {
            "Rgba32" => SKColorType.Rgba8888,
            "Bgra32" => SKColorType.Bgra8888,
            _ => throw new InvalidDataException("不支持的图片像素格式：" + image.PixelFormat)
        };
        using var bitmap = new SKBitmap(new SKImageInfo(image.Width, image.Height, color, SKAlphaType.Unpremul));
        for (var row = 0; row < image.Height; row++)
            System.Runtime.InteropServices.Marshal.Copy(image.Pixels.Span.Slice(row * image.Stride, image.Width * 4).ToArray(), 0,
                bitmap.GetPixels() + row * bitmap.RowBytes, image.Width * 4);
        using var encoded = bitmap.Encode(SKEncodedImageFormat.Png, 100) ?? throw new IOException("PNG 编码失败。");
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
        encoded.SaveTo(file);
        file.Flush(true);
    }
}

// TDMS 2.0: each frame has its own group so REPLACE and generation changes never silently concatenate snapshots.
public static class TdmsFrames
{
    public static void Append(string path, DataUpdate update)
    {
        using var file = new FileStream(path, FileMode.Append, FileAccess.Write);
        Write(file,update);file.Flush(true);
    }
    public static void Write(Stream file,DataUpdate update)
    {
        var signal = update.Signal;
        var group = $"/'frame_{update.Sequence}'";
        using var memory = new MemoryStream();
        using (var meta = new BinaryWriter(memory, Encoding.UTF8, leaveOpen: true))
        {
            meta.Write(3);
            Text(meta, "/"); meta.Write(uint.MaxValue); meta.Write(0);
            Text(meta, group); meta.Write(uint.MaxValue); meta.Write(0);
            Text(meta, group + "/'samples'"); meta.Write(20u); meta.Write(10u); meta.Write(1u); meta.Write((ulong)signal.Samples.Count);
            meta.Write(4);
            Text(meta, "wf_increment"); meta.Write(10u); meta.Write(1 / signal.SampleRateHz);
            Text(meta, "wf_start_offset"); meta.Write(10u); meta.Write(signal.StartTimeSeconds);
            Text(meta, "unit_string"); meta.Write(0x20u); Text(meta, signal.Measurement?.Unit ?? update.DataDescriptor?.Value?.Measurement?.Unit ?? update.DataDescriptor?.Value?.Unit ?? "");
            Text(meta, "generation_id"); meta.Write(0x20u); Text(meta, update.GenerationId);
        }
        using var writer = new BinaryWriter(file, Encoding.UTF8, leaveOpen: true);
        writer.Write(Encoding.ASCII.GetBytes("TDSm")); writer.Write(14u); writer.Write(4713u);
        writer.Write((ulong)(memory.Length + signal.Samples.Count * 8L)); writer.Write((ulong)memory.Length);
        writer.Write(memory.ToArray());
        foreach (var sample in signal.Samples) writer.Write(sample);
        writer.Flush();
    }
    private static void Text(BinaryWriter writer, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text); writer.Write(bytes.Length); writer.Write(bytes);
    }
}

public interface IClientCaptureArchive : IDisposable
{
    Task<CaptureResult> Completion { get; }
    void Accept(DataUpdate update);
    void Fail(Exception error);
}
public sealed class CaptureArchive : IClientCaptureArchive
{
    private readonly string sn, runId;
    private readonly MotorDirection direction;
    private readonly Dictionary<string, (bool Started, bool Ended)> endpoints;
    private readonly string signalEndpoint, originalEndpoint, overlayEndpoint, predictionEndpoint, contractHash;
    private readonly Dictionary<string, string> generations = [];
    private readonly StreamWriter metadata;
    private readonly string fileStem,tdmsFileName;
    private readonly bool writeTdms;
    private readonly WorkflowProfile? profile;
    private readonly IDetectionBoxDecoder boxDecoder;
    private DetectionBoxPayload? boxPayload;
    private DetectionReview? detection;
    private string? rawBoxJson;
    private int originalWidth, originalHeight;
    private long boxSequence;
    private FileStream? tdms;
    private string? scopeId, original, overlay, signalGeneration;
    private bool? passed;
    private bool finalized;
    private long samples, nextSample;
    private double rate;
    private readonly List<double> calibratedSamples = [];
    private string unit = "";
    private readonly TaskCompletionSource<CaptureResult> done = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public string DirectoryPath { get; }
    public string DataFilePath=>Path.Combine(DirectoryPath,tdmsFileName);
    public Task<CaptureResult> Completion => done.Task;
    public string? ScopeId => scopeId;

    public CaptureArchive(string root, string serialNumber, MotorDirection direction, string runId, WorkflowProfile? profile = null, bool writeTdms = true,
        IDetectionBoxDecoder? boxDecoder = null)
    {
        this.profile = profile; this.boxDecoder = boxDecoder ?? new JsonDetectionBoxDecoder();
        profile?.BoxOutput?.Validate();
        this.writeTdms = writeTdms;
        this.sn = serialNumber; this.direction = direction; this.runId = runId;
        signalEndpoint = profile?.Signal ?? WorkflowContract.Signal;
        originalEndpoint = profile?.Original ?? WorkflowContract.Original;
        overlayEndpoint = profile?.Overlay ?? WorkflowContract.Overlay;
        predictionEndpoint = profile?.Prediction ?? WorkflowContract.Passed;
        contractHash = profile?.Hash ?? WorkflowContract.Hash;
        endpoints = (profile?.CaptureEndpoints ?? [signalEndpoint, originalEndpoint, overlayEndpoint, predictionEndpoint]).ToDictionary(x => x, _ => (false, false));
        var safe = new string(serialNumber.Take(128).Select(c => Path.GetInvalidFileNameChars().Contains(c) || char.IsControl(c) ? '_' : c).ToArray()).Trim();
        if(string.IsNullOrWhiteSpace(safe))safe="采集";
        string directionLabel=direction switch {MotorDirection.Forward=>"正转",MotorDirection.Reverse=>"反转",_=>throw new ArgumentOutOfRangeException(nameof(direction))};
        DirectoryPath=ReserveDirectory(root,$"{safe}_{directionLabel}");
        fileStem=Path.GetFileName(DirectoryPath);tdmsFileName=fileStem+".tdms";
        WriteManifest(false, "采集中，尚未完成。");
        metadata = new StreamWriter(new FileStream(Path.Combine(DirectoryPath, "frames.jsonl"), FileMode.CreateNew), new UTF8Encoding(false));
        // All failures are also delivered to the awaiting caller; observing here covers failures before Trigger acknowledgment.
        _ = done.Task.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
    }

    public void Accept(DataUpdate update)
    {
        if (finalized) throw new InvalidDataException("采集结束后收到额外数据。");
        if (update.Scope is not { Kind: "capture" } scope || string.IsNullOrWhiteSpace(scope.Id))
            throw new InvalidDataException("无法将无 capture Scope 的结果关联到当前电机。");
        if (update.RunId != runId || !endpoints.TryGetValue(update.EndpointId, out var state)) throw new InvalidDataException("采集身份不匹配。");
        if (scopeId is null) scopeId = scope.Id;
        if (scope.Id != scopeId) throw new InvalidDataException("当前采集收到另一 Scope 的数据，已阻止结果串组。");
        if (state.Ended || (!state.Started && !scope.Starts) || (state.Started && scope.Starts)) throw new InvalidDataException("采集 starts/ends 边界不完整或重复。");
        endpoints[update.EndpointId] = (true, scope.Ends);
        if (!generations.TryGetValue(update.EndpointId, out var generation) || generation != update.GenerationId)
        {
            generations[update.EndpointId] = update.GenerationId;
            if (update.EndpointId == originalEndpoint) { original = null; originalWidth = originalHeight = 0; }
            else if (update.EndpointId == overlayEndpoint) overlay = null;
            else if (update.EndpointId == predictionEndpoint) passed = null;
            else if (update.EndpointId == signalEndpoint) { samples = 0; rate = 0; signalGeneration = null; calibratedSamples.Clear(); unit = ""; }
            else if (update.EndpointId == profile?.BoxOutput?.EndpointId) { boxPayload = null; rawBoxJson = null; detection = null; boxSequence = 0; }
        }
        var frame = update.Clone();
        string? file = null;
        switch (update.PayloadCase)
        {
            case DataUpdate.PayloadOneofCase.Image:
                if (update.EndpointId != originalEndpoint && update.EndpointId != overlayEndpoint) throw new InvalidDataException("图片端点不匹配。");
                if (update.DataDescriptor?.Shape != "image") throw new InvalidDataException("缺少图片描述符。");
                file = $"{fileStem}_{(update.EndpointId == originalEndpoint ? "原图" : "推理图")}_{update.Sequence}.png";
                ImageFile.WritePng(update.Image, Path.Combine(DirectoryPath, file));
                if (update.EndpointId == originalEndpoint) { original = file; originalWidth = update.Image.Width; originalHeight = update.Image.Height; } else overlay = file;
                frame.Image.Pixels = ByteString.Empty;
                break;
            case DataUpdate.PayloadOneofCase.Scalar:
                if (profile?.BoxOutput is { } boxes && update.EndpointId == boxes.EndpointId)
                {
                    if (update.Scalar.ValueCase == Scalar.ValueOneofCase.None && scope.Ends) break;
                    // Save the received content even if subsequent decoding or geometry checks fail.
                    rawBoxJson = update.Scalar.ValueCase == Scalar.ValueOneofCase.Text ? update.Scalar.Text : JsonFormatter.Default.Format(update.Scalar);
                    boxPayload = null; detection = null;
                    boxSequence = update.Sequence;
                    WriteDetectionJson(false, "等待完整波形、原图及框列表结束边界");
                    boxPayload = boxDecoder.Decode(update, boxes);
                    WriteDetectionJson(false, "等待完整波形、原图及框列表结束边界");
                    break;
                }
                if (update.EndpointId != predictionEndpoint) throw new InvalidDataException("结果端点不匹配。");
                if (update.Scalar.ValueCase != Scalar.ValueOneofCase.None || !scope.Ends) passed = update.Scalar.ValueCase switch
                {
                    Scalar.ValueOneofCase.Boolean => update.Scalar.Boolean,
                    Scalar.ValueOneofCase.None => null,
                    _ => throw new InvalidDataException("推理结果不是布尔值。")
                };
                break;
            case DataUpdate.PayloadOneofCase.Signal:
                if (update.EndpointId != signalEndpoint || update.DataDescriptor?.Shape != "signal") throw new InvalidDataException("信号端点或描述符不匹配。");
                var signal = update.Signal;
                if (signal.Samples.Count > 0 && (!double.IsFinite(signal.SampleRateHz) || signal.SampleRateHz <= 0 || signal.Samples.Any(x => !double.IsFinite(x))))
                    throw new InvalidDataException("采样率或采样值不合法。");
                if (signal.Samples.Count > 0)
                {
                    if (signalGeneration != update.GenerationId || update.Mode == UpdateMode.Replace)
                    {
                        signalGeneration = update.GenerationId; samples = 0; nextSample = signal.StartSampleIndex; rate = signal.SampleRateHz; calibratedSamples.Clear();
                        unit = signal.Measurement?.Unit ?? update.DataDescriptor?.Value?.Measurement?.Unit ?? update.DataDescriptor?.Value?.Unit ?? "";
                    }
                    else if (update.Mode != UpdateMode.Append || update.AppendKind != AppendKind.Samples)
                        throw new InvalidDataException("不支持的信号更新方式。");
                    if (signal.StartSampleIndex != nextSample || signal.SampleRateHz != rate) throw new InvalidDataException("采集样本索引不连续或采样率发生变化。");
                    samples += signal.Samples.Count; nextSample += signal.Samples.Count;
                    if (samples > rate * 3 + 1) throw new InvalidDataException("返回采集长度超过 3 秒，请检查 Workflow 的采集时长。");
                    calibratedSamples.AddRange(signal.Samples);
                    // One buffered file per finite capture. Durable flush belongs at capture completion, not every 20ms block.
                    if (writeTdms)
                    {
                        tdms??=new FileStream(DataFilePath,FileMode.CreateNew,FileAccess.Write,FileShare.Read,64*1024);
                        TdmsFrames.Write(tdms,update);
                    }
                }
                file = writeTdms ? tdmsFileName : null;
                frame.Signal.Samples.Clear();
                break;
            case DataUpdate.PayloadOneofCase.None: break; // Empty payloads still carry boundaries.
            default: throw new InvalidDataException("收到不支持的采集载荷。");
        }
        using var header = JsonDocument.Parse(JsonFormatter.Default.Format(frame));
        metadata.WriteLine(JsonSerializer.Serialize(new { file, tdms_group = !writeTdms || update.Signal is null ? null : $"frame_{update.Sequence}", sample_count = update.Signal?.Samples.Count, update = header.RootElement }));
        if (!endpoints.Values.All(x => x.Ended)) return;
        if (samples == 0 || rate <= 0 || Math.Abs(samples - rate * 3) > 1) throw new InvalidDataException($"采集长度不是 3 秒：{samples} 点 / {rate} Hz。");
        if (profile?.BoxOutput is { } boxContract)
        {
            if (original is null || boxPayload is null) throw new InvalidDataException("原图或框列表缺失；未收到列表不能视为无检测框。");
            if (boxPayload.ImageWidth is {} w && w != originalWidth || boxPayload.ImageHeight is {} h && h != originalHeight)
                throw new InvalidDataException("框列表参考图尺寸与本次原图不匹配。");
            detection = DetectionReviewer.Evaluate(boxPayload.Boxes, boxPayload.Coordinates, originalWidth, originalHeight, boxContract.Rules, boxContract.Geometry, boxContract.ClipToImage);
            overlay = fileStem + "_推理图.png";
            DetectionOverlayRenderer.Write(Path.Combine(DirectoryPath, original), Path.Combine(DirectoryPath, overlay), detection);
            passed = detection.Passed;
            WriteDetectionJson(true, null);
        }
        if (original is null || overlay is null || passed is null) throw new InvalidDataException("原图、推理图或布尔结果缺失。");
        tdms?.Flush(true);tdms?.Dispose();tdms=null;
        metadata.Flush(); ((FileStream)metadata.BaseStream).Flush(true); metadata.Dispose();
        WriteManifest(true, null);
        finalized = true;
        done.TrySetResult(new CaptureResult(direction, runId, scopeId, passed.Value,
            Path.Combine(DirectoryPath, original), Path.Combine(DirectoryPath, overlay), DirectoryPath, samples, rate)
            { CalibratedSamples = calibratedSamples.ToArray(), Unit = unit,DataFile=writeTdms ? DataFilePath : "",
                Detection = detection, DetectionJson = detection is null ? "" : Path.Combine(DirectoryPath, fileStem + ".json") });
    }

    public void Fail(Exception error)
    {
        if (finalized) return;
        finalized = true;
        List<Exception> errors=[error];
        try {tdms?.Dispose();}catch(Exception ex){errors.Add(ex);}finally{tdms=null;}
        try {metadata.Dispose();}catch(Exception ex){errors.Add(ex);}
        if (profile?.BoxOutput is not null && File.Exists(Path.Combine(DirectoryPath, fileStem + ".json")))
            try { WriteDetectionJson(false, error.Message); } catch (Exception ex) { errors.Add(ex); }
        try {WriteManifest(false,error.Message);}catch(Exception ex){errors.Add(ex);}
        done.TrySetException(errors.Count==1?error:new AggregateException(errors));
    }
    private void WriteManifest(bool complete, string? reason)
    {
        var temp = Path.Combine(DirectoryPath, "capture.json.tmp");
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            complete, reason, serial_number = sn, direction = direction.ToString(), run_id = runId, scope_id = scopeId,
            contract_hash = contractHash, samples, sample_rate_hz = rate, passed, original, overlay,data_file=writeTdms ? tdmsFileName : null, native_archive_reference=writeTdms ? null : "native-archive.json",
            native_archive_complete=writeTdms ? (bool?)null : false,
            detection_mode = profile?.BoxOutput is null ? "legacy-passed" : "host-box-review-v1",
            detection_json = rawBoxJson is null ? null : fileStem + ".json",
            endpoints = endpoints.ToDictionary(x => x.Key, x => new { started = x.Value.Started, ended = x.Value.Ended })
        }, new JsonSerializerOptions { WriteIndented = true });
        using (var file = new FileStream(temp, FileMode.Create)) { file.Write(bytes); file.Flush(true); }
        File.Move(temp, Path.Combine(DirectoryPath, "capture.json"), overwrite: true);
    }
    private void WriteDetectionJson(bool complete, string? error)
    {
        string path = Path.Combine(DirectoryPath, fileStem + ".json"), temp = path + ".tmp";
        var document = new
        {
            schemaVersion = 1, complete, error, station = profile?.Station.ToString(),
            channel = profile?.Channel, direction = direction.ToString(),
            runId, scopeId, contractHash, dataFile = tdmsFileName, overlay,
            endpoint = profile?.BoxOutput?.EndpointId, sequence = boxSequence,
            generation = profile?.BoxOutput is { } contract && generations.TryGetValue(contract.EndpointId, out var generation) ? generation : null,
            original, imageWidth = originalWidth, imageHeight = originalHeight,
            coordinates = profile?.BoxOutput?.Coordinates, rawPayload = rawBoxJson, rawBoxes = boxPayload?.Boxes,
            detection, rules = profile?.BoxOutput?.Rules, geometry = profile?.BoxOutput?.Geometry
        };
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(document, JsonDetectionBoxDecoder.JsonOptions);
        using (var output = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None)) { output.Write(bytes); output.Flush(true); }
        File.Move(temp, path, overwrite: true);
    }
    public void Dispose() { if (!finalized) Fail(new OperationCanceledException("采集未完成。")); }
    private static string ReserveDirectory(string root,string name)
    {
        string directory=Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        Directory.CreateDirectory(directory);
        string pending=Path.Combine(directory,".capture-"+Guid.NewGuid().ToString("N")+".tmp");
        Directory.CreateDirectory(pending);
        try
        {
            for(int attempt=1;attempt<=10000;attempt++)
            {
                string target=Path.Combine(directory,name+(attempt==1?"":$"_{attempt:00}"));
                if(!string.Equals(Path.GetDirectoryName(target),directory,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("采集目录超出保存根目录。");
                try{Directory.Move(pending,target);return target;}
                catch(IOException)when(Directory.Exists(target)||File.Exists(target)){ }
            }
            throw new IOException("同名采集目录过多，无法分配新目录。");
        }
        finally {if(Directory.Exists(pending))Directory.Delete(pending,recursive:false);}
    }
}
