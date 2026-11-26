using System.Text.Json;
using Algocade.Workflow.Protocol;
using Jiehe.Algocade.Core;
using Jiehe.Algocade.Core.Models;
using Jiehe.Algocade.Core.Services;
using Jiehe.Algocade.Desktop.ViewModels;
using Xunit;

namespace Jiehe.Algocade.Tests;

public sealed class NativeDetectionBoxTests
{
    private static DataUpdate Native(WorkflowProfile p, string text) => new()
    {
        RunId = "run-1", EndpointId = p.BoxOutput!.EndpointId, GenerationId = "boxes-scope-1", Sequence = 1,
        Mode = UpdateMode.Append, AppendKind = AppendKind.Items, StreamTypeId = "scoped-string",
        Scope = new() { Id = "scope-1", Kind = "capture", Starts = true, Ends = true }, Scalar = new() { Text = text }
    };
    [Theory] [InlineData(StationId.A, "CH0", "AI0")] [InlineData(StationId.B, "CH1", "AI1")]
    public void UserFacingChannelsAreZeroBasedAndKeepStationEndpoints(StationId station, string channel, string physical)
    {
        var p = WorkflowProfile.CurrentDetectionExport(station);
        using var stationUi = new StationViewModel(station);
        Assert.Equal(channel, p.Channel); Assert.Contains(channel, p.Title); Assert.Contains(channel, stationUi.Title);
        Assert.Equal(station == StationId.A ? WorkflowContract.Signal : WorkflowContract.SignalB, p.Signal);
        using var graph = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "AlgocadeProject", p.Workflow)));
        var nodes = graph.RootElement.GetProperty("nodes").EnumerateArray().ToArray();
        var source = nodes.Single(n => n.GetProperty("typeId").GetString() == "device.source.analog-input");
        string calibrationId = graph.RootElement.GetProperty("recordings").EnumerateArray().Single(r => r.GetProperty("id").GetString() == p.Continuous).GetProperty("nodeId").GetString()!;
        var wire = graph.RootElement.GetProperty("connections").EnumerateArray().Single(c => c.GetProperty("sourceNodeId").GetString() == source.GetProperty("id").GetString() && c.GetProperty("targetNodeId").GetString() == calibrationId);
        int index = int.Parse(wire.GetProperty("sourcePortId").GetString()![2..]);
        Assert.Equal(physical, source.GetProperty("config").GetProperty("channels")[index].GetProperty("physicalName").GetString());
        Assert.Equal(channel, "CH" + index);
        Assert.DoesNotContain(p.Overlay, p.ObservationIds); Assert.DoesNotContain(p.Prediction, p.ObservationIds); Assert.Equal(4, p.ObservationIds.Length);
    }
    [Theory] [InlineData("[]", true)] [InlineData("[[[20,-1],[40,257],0]]", false)]
    public void ActualTupleShapeSupportsEmptyAndNonemptyAppendItemsWithoutInventedThresholds(string text, bool passed)
    {
        var p = WorkflowProfile.CurrentDetectionExport(StationId.A); p.BoxOutput!.Validate();
        var raw = new JsonDetectionBoxDecoder().Decode(Native(p, text), p.BoxOutput);
        var result = DetectionReviewer.Evaluate(raw.Boxes, raw.Coordinates, 599, 256, p.BoxOutput.Rules, p.BoxOutput.Geometry, p.BoxOutput.ClipToImage);
        Assert.Equal(passed, result.Passed); Assert.False(result.SecondaryApplied); Assert.Null(result.NgBoxCount);
        if (!passed)
        {
            Assert.Equal(-1, raw.Boxes[0].Y1); Assert.Equal(257, raw.Boxes[0].Y2);
            Assert.Equal(0, result.NormalizedBoxes[0].Y1); Assert.Equal(1, result.NormalizedBoxes[0].Y2);
            Assert.Contains("已关闭", result.Reason);
        }
    }
    [Fact] public void CalibratedNativeBoxesUseIndependentEventsAfterClipping()
    {
        var p = WorkflowProfile.CurrentDetectionExport(StationId.A);
        var payload = new JsonDetectionBoxDecoder().Decode(Native(p, "[[[20,-1],[40,257],0],[[300,0],[320,256],0]]"), p.BoxOutput!);
        var result = DetectionReviewer.Evaluate(payload.Boxes, payload.Coordinates, 599, 256, DetectionReviewTests.Rules, new(), true);
        Assert.False(result.Passed); Assert.True(result.SecondaryApplied); Assert.Equal(2, result.NgBoxCount);
    }
    [Theory] [InlineData("null")] [InlineData("[[[1,2],[3],0]]")] [InlineData("[[[1,2],[3,4]]]")]
    public void MalformedTuplesAreNotEmptyDetections(string text)
    {
        var p = WorkflowProfile.CurrentDetectionExport(StationId.A);
        Assert.Throws<InvalidDataException>(() => new JsonDetectionBoxDecoder().Decode(Native(p,text),p.BoxOutput!));
    }
    [Theory] [InlineData("0")] [InlineData("123")] [InlineData("null")] [InlineData("\"unused\"")]
    public void ThirdItemIsIgnoredAndNeverBecomesLabelConfidenceOrStation(string placeholder)
    {
        var p = WorkflowProfile.CurrentDetectionExport(StationId.B);
        var raw = new JsonDetectionBoxDecoder().Decode(Native(p, "[[[20,0],[40,100]," + placeholder + "]]"), p.BoxOutput!);
        Assert.Equal(new DetectionBox(20,0,40,100), Assert.Single(raw.Boxes));
    }
    [Theory] [InlineData(StationId.A,MotorDirection.Forward)] [InlineData(StationId.B,MotorDirection.Reverse)]
    public async Task NativeArchiveSavesRawCoordinatesChannelAndModeAlongsideRedrawnImage(StationId station, MotorDirection direction)
    {
        using var temp = new Scratch(); var p = WorkflowProfile.CurrentDetectionExport(station);
        using var archive = new CaptureArchive(temp.Path, "OK_型号_系列_产线_20261125_120000", direction, "run-1", p);
        string text = "[[[20,-1],[40,101],0]]";
        archive.Accept(Native(p, text)); archive.Accept(Frames.Frame(p.Signal)); archive.Accept(DetectionArchiveTests.Original(p, "scope-1"));
        var result = await archive.Completion; Assert.False(result.Passed); Assert.False(result.Detection!.SecondaryApplied);
        Assert.Equal(Path.ChangeExtension(result.DataFile, ".json"), result.DetectionJson);
        using var json = JsonDocument.Parse(File.ReadAllBytes(result.DetectionJson)); var root = json.RootElement;
        Assert.Equal(p.Channel, root.GetProperty("channel").GetString()); Assert.Equal(text, root.GetProperty("rawPayload").GetString());
        Assert.Equal(-1, root.GetProperty("rawBoxes")[0].GetProperty("y1").GetDouble());
        Assert.False(root.GetProperty("detection").GetProperty("secondaryApplied").GetBoolean());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("detection").GetProperty("ngBoxCount").ValueKind);
    }
}
