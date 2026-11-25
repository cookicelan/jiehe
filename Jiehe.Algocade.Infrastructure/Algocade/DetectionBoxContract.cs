using System.Text.Json;
using System.Text.Json.Serialization;
using Algocade.Workflow.Protocol;
using Jiehe.Algocade.Core.Models;

namespace Jiehe.Algocade.Infrastructure.Algocade;

/// <summary>Explicit authored endpoints and the native tuple format verified with the installed Runtime.</summary>
public sealed record DetectionBoxContract(string EndpointId, string ObserveMethod, BoxCoordinateSpace Coordinates,
    DetectionRules? Rules, DetectionGeometry Geometry)
{
    public const string NativeFormat = "algocade-scoped-box-tuples-v1";
    public string PayloadFormat { get; init; } = "jiehe-boxes-v1-scalar-json";
    public bool ClipToImage => PayloadFormat == NativeFormat;
    public void Validate()
    {
        if (Geometry is null || Rules is null && PayloadFormat != NativeFormat) throw new InvalidDataException("缺少二次判定阈值或图像轴配置。");
        Rules?.Validate();
        double[] axes = [Geometry.DurationSeconds, Geometry.PlotLeft, Geometry.PlotTop, Geometry.PlotWidth, Geometry.PlotHeight];
        if (axes.Any(x => !double.IsFinite(x)) || Math.Abs(Geometry.DurationSeconds - 3) > 1e-9 || Geometry.PlotLeft < 0 || Geometry.PlotTop < 0 ||
            Geometry.PlotWidth <= 0 || Geometry.PlotHeight <= 0 || Geometry.PlotLeft + Geometry.PlotWidth > 1 || Geometry.PlotTop + Geometry.PlotHeight > 1)
            throw new InvalidDataException("目标检测时间轴须为3秒，并提供原图内的有效时频区域。");
        if (string.IsNullOrWhiteSpace(EndpointId) || !ObserveMethod.StartsWith("/algocade.workflow.v1.WorkflowRuntime/Observe_", StringComparison.Ordinal) ||
            ObserveMethod.Count(c => c == '/') != 2 || ObserveMethod.Any(char.IsWhiteSpace) ||
            PayloadFormat is not ("jiehe-boxes-v1-scalar-json" or NativeFormat) || !Enum.IsDefined(Coordinates) ||
            PayloadFormat == NativeFormat && Coordinates != BoxCoordinateSpace.Pixels)
            throw new InvalidDataException("框列表适配配置无效；请以研发交付的端点、RPC和载荷格式为准。");
    }
}
public sealed record DetectionBoxPayload(DetectionBox[] Boxes, BoxCoordinateSpace Coordinates, int? ImageWidth = null, int? ImageHeight = null);
public interface IDetectionBoxDecoder
{
    DetectionBoxPayload Decode(DataUpdate update, DetectionBoxContract contract);
}
/// <summary>Native scoped tuple JSON plus the isolated local interchange schema.</summary>
public sealed class JsonDetectionBoxDecoder : IDetectionBoxDecoder
{
    public static JsonSerializerOptions JsonOptions { get; } = CreateOptions();
    private static JsonSerializerOptions CreateOptions()
    {
        var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true, RespectRequiredConstructorParameters = true };
        options.Converters.Add(new JsonStringEnumConverter());
        return options;
    }
    public DetectionBoxPayload Decode(DataUpdate update, DetectionBoxContract contract)
    {
        if (contract.PayloadFormat == DetectionBoxContract.NativeFormat) return DecodeNative(update, contract);
        if (contract.PayloadFormat != "jiehe-boxes-v1-scalar-json" || update.Scalar?.ValueCase != Scalar.ValueOneofCase.Text ||
            update.Mode != UpdateMode.Replace || update.Scalar.Text.Length > 4 * 1024 * 1024)
            throw new InvalidDataException("框列表载荷与当前适配器不匹配；仅支持显式的完整列表替换。");
        using var json = JsonDocument.Parse(update.Scalar.Text);
        var root = json.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("boxes", out var boxes) || boxes.ValueKind != JsonValueKind.Array ||
            boxes.GetArrayLength() > 4096 || !root.TryGetProperty("coordinates", out var coordinates) || coordinates.ValueKind != JsonValueKind.String ||
            coordinates.GetString() != contract.Coordinates.ToString())
            throw new InvalidDataException("框列表缺少boxes数组或明确的坐标单位；缺失列表不能当作空列表。");
        var values = new List<DetectionBox>();
        foreach (var box in boxes.EnumerateArray())
        {
            foreach (string key in new[] { "x1", "y1", "x2", "y2" })
                if (!box.TryGetProperty(key, out var number) || number.ValueKind != JsonValueKind.Number || !number.TryGetDouble(out double value) || !double.IsFinite(value))
                    throw new InvalidDataException("框列表角点字段缺失或不是有限数值。");
            values.Add(box.Deserialize<DetectionBox>(JsonOptions) ?? throw new InvalidDataException("框不能为空。"));
        }
        int? Dimension(string name) => root.TryGetProperty(name, out var value) ? value.GetInt32() : null;
        return new(values.ToArray(), contract.Coordinates, Dimension("imageWidth"), Dimension("imageHeight"));
    }
    private static DetectionBoxPayload DecodeNative(DataUpdate update, DetectionBoxContract contract)
    {
        // Observed from the installed 2026-11-25 Runtime: scalar.text is a whole list in APPEND/ITEMS.
        if (update.Scalar?.ValueCase != Scalar.ValueOneofCase.Text || update.Scalar.Text.Length > 4 * 1024 * 1024 ||
            !(update.Mode == UpdateMode.Replace || update.Mode == UpdateMode.Append && update.AppendKind == AppendKind.Items) ||
            contract.Coordinates != BoxCoordinateSpace.Pixels)
            throw new InvalidDataException("AlgoCade检测框不是已确认的像素坐标列表载荷。");
        using var json = JsonDocument.Parse(update.Scalar.Text);
        var root = json.RootElement;
        if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() > 4096) throw new InvalidDataException("AlgoCade检测框必须为完整数组。");
        var boxes = new List<DetectionBox>();
        foreach (var item in root.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Array || item.GetArrayLength() != 3 ||
                item[0].ValueKind != JsonValueKind.Array || item[0].GetArrayLength() != 2 ||
                item[1].ValueKind != JsonValueKind.Array || item[1].GetArrayLength() != 2)
                throw new InvalidDataException("AlgoCade框项须为[[x1,y1],[x2,y2],占位值]。");
            double Coordinate(JsonElement value) => value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var n) && double.IsFinite(n)
                ? n : throw new InvalidDataException("AlgoCade框坐标不是有限数值。");
            // The author confirmed the third item has no meaning. Only rawPayload retains it.
            boxes.Add(new(Coordinate(item[0][0]), Coordinate(item[0][1]), Coordinate(item[1][0]), Coordinate(item[1][1])));
        }
        return new(boxes.ToArray(), BoxCoordinateSpace.Pixels);
    }
}
public static class DetectionPipelineConfiguration
{
    private sealed record Entry(StationId Station, string Workflow, string ContractHash, DetectionBoxContract Output);
    private sealed record Configuration(bool Enabled, Entry[] Stations);
    public static WorkflowProfile Resolve(string projectDirectory, WorkflowProfile legacy)
    {
        string path = Path.Combine(projectDirectory, "detection-pipeline.json");
        if (!File.Exists(path)) return legacy;
        var value = JsonSerializer.Deserialize<Configuration>(File.ReadAllBytes(path), JsonDetectionBoxDecoder.JsonOptions)
            ?? throw new InvalidDataException("目标检测适配配置为空。");
        if (!value.Enabled) return legacy;
        var entries = value.Stations ?? throw new InvalidDataException("缺少工位框列表配置。");
        if (entries.Length != 2 || entries.Count(e => e.Station == StationId.A) != 1 || entries.Count(e => e.Station == StationId.B) != 1)
            throw new InvalidDataException("启用框列表时须分别配置A/B工位，禁止沿用另一工位的配置。");
        var entry = entries.Single(e => e.Station == legacy.Station);
        if (string.IsNullOrWhiteSpace(entry.Workflow) || Path.GetFileName(entry.Workflow) != entry.Workflow ||
            string.IsNullOrWhiteSpace(entry.ContractHash) || entry.ContractHash.Length != 64 || !entry.ContractHash.All(Uri.IsHexDigit) || entry.Output is null)
            throw new InvalidDataException("新工程文件名、契约指纹或框列表端点配置无效。");
        entry.Output.Validate();
        if (new[] { legacy.Continuous, legacy.Signal, legacy.Original, legacy.Overlay, legacy.Prediction }.Contains(entry.Output.EndpointId))
            throw new InvalidDataException("框列表端点不能与已有端点重名。");
        return legacy with { Workflow = entry.Workflow, Hash = entry.ContractHash, BoxOutput = entry.Output };
    }
}
