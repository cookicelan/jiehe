using System.Text.Json;
using Algocade.Workflow.Protocol;
using Google.Protobuf;
using Jiehe.Algocade.Core;
using Jiehe.Algocade.Core.Models;
using SkiaSharp;
using Xunit;

namespace Jiehe.Algocade.Tests;

public sealed class DetectionArchiveTests
{
    internal static WorkflowProfile Profile(StationId station = StationId.A) => WorkflowProfile.For(station) with
    {
        BoxOutput = new("test-boxes-" + station, "/algocade.workflow.v1.WorkflowRuntime/Observe_TestBoxes" + station,
            BoxCoordinateSpace.Normalized, DetectionReviewTests.Rules, new())
    };
    internal static DataUpdate Boxes(WorkflowProfile profile, string scope, params DetectionBox[] boxes)
        => new() { RunId = "run-1", EndpointId = profile.BoxOutput!.EndpointId, GenerationId = "boxes-" + scope,
            Sequence = 1, Mode = UpdateMode.Replace, Scope = new() { Id = scope, Kind = "capture", Starts = true, Ends = true },
            Scalar = new() { Text = JsonSerializer.Serialize(new { boxes, coordinates = "Normalized", imageWidth = 100, imageHeight = 100 }, JsonDetectionBoxDecoder.JsonOptions) } };
    internal static DataUpdate Original(WorkflowProfile profile, string scope)
    {
        var image = Frames.Frame(profile.Original, scope);
        image.Image = new() { Width = 100, Height = 100, Stride = 400, PixelFormat = "Rgba32", Pixels = ByteString.CopyFrom(Enumerable.Repeat((byte)255, 40000).ToArray()) };
        return image;
    }
    [Theory] [InlineData(StationId.A, MotorDirection.Forward)] [InlineData(StationId.A, MotorDirection.Reverse)]
    [InlineData(StationId.B, MotorDirection.Forward)] [InlineData(StationId.B, MotorDirection.Reverse)]
    public async Task CorrectStationDirectionPairingAndSameStemAudit(StationId station, MotorDirection direction)
    {
        using var temp = new Scratch(); var profile = Profile(station);
        using var archive = new CaptureArchive(temp.Path, "OK_型号_系列_产线_20261125_120000", direction, "run-1", profile);
        Assert.DoesNotContain(profile.Overlay, profile.ObservationIds); Assert.DoesNotContain(profile.Prediction, profile.ObservationIds);
        archive.Accept(Boxes(profile, "capture-1", DetectionReviewTests.Stutter(.1), DetectionReviewTests.Stutter(.6)));
        Assert.False(archive.Completion.IsCompleted);
        archive.Accept(Original(profile, "capture-1")); Assert.False(archive.Completion.IsCompleted);
        archive.Accept(Frames.Frame(profile.Signal, "capture-1"));
        var result = await archive.Completion;
        Assert.False(result.Passed); Assert.Equal(2, result.Detection!.NgBoxCount);
        Assert.Equal(Path.ChangeExtension(result.DataFile, ".json"), result.DetectionJson);
        Assert.Equal(result.Directory, Path.GetDirectoryName(result.OverlayImage));
        using var audit = JsonDocument.Parse(File.ReadAllBytes(result.DetectionJson));
        var json = audit.RootElement; Assert.True(json.GetProperty("complete").GetBoolean());
        Assert.Equal(station.ToString(), json.GetProperty("station").GetString());
        Assert.Equal(station == StationId.A ? "CH0" : "CH1", json.GetProperty("channel").GetString());
        Assert.Equal(direction.ToString(), json.GetProperty("direction").GetString());
        Assert.Equal("capture-1", json.GetProperty("scopeId").GetString());
        Assert.Equal(2, json.GetProperty("rawBoxes").GetArrayLength());
        using var bitmap = SKBitmap.Decode(result.OverlayImage); Assert.Equal(SKColors.Red, bitmap.GetPixel(10, 50));
        using var original = SKBitmap.Decode(result.OriginalImage); Assert.Equal(SKColors.White, original.GetPixel(10, 50));
    }
    [Theory] [InlineData(StationId.A, MotorDirection.Forward)] [InlineData(StationId.A, MotorDirection.Reverse)]
    [InlineData(StationId.B, MotorDirection.Forward)] [InlineData(StationId.B, MotorDirection.Reverse)]
    public async Task RejectedBoxesStayInJsonButOnlyMergedNgBoxesAreDrawn(StationId station, MotorDirection direction)
    {
        using var temp = new Scratch(); var p = Profile(station);
        using var archive = new CaptureArchive(temp.Path, "OK_型号_系列_产线_20261125_120000", direction, "run-1", p);
        archive.Accept(Boxes(p,"scope-1",new(.1,.1,.15,.15),new(.4,.1,.5,.9),new(.45,.1,.55,.9)));
        archive.Accept(Frames.Frame(p.Signal)); archive.Accept(Original(p,"scope-1"));
        var result = await archive.Completion;
        Assert.True(result.Passed); Assert.Equal(1,result.Detection!.NgBoxCount);
        Assert.Equal(new[]{1,2},Assert.Single(result.Detection.MergedGroups).SourceBoxIndices);
        using var bitmap=SKBitmap.Decode(result.OverlayImage);
        Assert.Equal(SKColors.White,bitmap.GetPixel(10,12)); Assert.Equal(SKColors.Red,bitmap.GetPixel(40,50));
        using var audit=JsonDocument.Parse(File.ReadAllBytes(result.DetectionJson)); var root=audit.RootElement;
        Assert.Equal(3,root.GetProperty("rawBoxes").GetArrayLength());
        var review=root.GetProperty("detection"); Assert.Equal(3,review.GetProperty("candidates").GetArrayLength());
        Assert.False(review.GetProperty("candidates")[0].GetProperty("accepted").GetBoolean());
        Assert.Equal(1,review.GetProperty("ngBoxCount").GetInt32());
        Assert.Equal(.25,review.GetProperty("mergeOverlapRatio").GetDouble());
        Assert.Equal(1,review.GetProperty("mergedGroups")[0].GetProperty("sourceBoxIndices")[0].GetInt32());
    }
    [Theory] [InlineData(StationId.A,MotorDirection.Forward)] [InlineData(StationId.A,MotorDirection.Reverse)]
    [InlineData(StationId.B,MotorDirection.Forward)] [InlineData(StationId.B,MotorDirection.Reverse)]
    public async Task SingleOriginalAboveUpperSavesNgBadgeAndAuditableDecision(StationId station,MotorDirection direction)
    {
        using var temp=new Scratch();var p=Profile(station);p=p with{BoxOutput=p.BoxOutput! with{Rules=DetectionReviewTests.Rules with{MaxLengthPixels=60}}};
        using var archive=new CaptureArchive(temp.Path,"SN",direction,"run-1",p);
        archive.Accept(Boxes(p,"scope-1",DetectionReviewTests.Stutter(.1)));archive.Accept(Original(p,"scope-1"));archive.Accept(Frames.Frame(p.Signal));
        var result=await archive.Completion;Assert.False(result.Passed);Assert.Equal(1,result.Detection!.NgBoxCount);Assert.Equal(1,result.Detection.UpperLimitNgCount);
        using var audit=JsonDocument.Parse(File.ReadAllBytes(result.DetectionJson));
        Assert.Equal(60,audit.RootElement.GetProperty("rules").GetProperty("maxLengthPixels").GetDouble());
        Assert.Equal(1,audit.RootElement.GetProperty("detection").GetProperty("upperLimitNgCount").GetInt32());
        Assert.Contains("长度",audit.RootElement.GetProperty("detection").GetProperty("candidates")[0].GetProperty("upperExceeded")[0].GetString());
        using var bitmap=SKBitmap.Decode(result.OverlayImage);Assert.Equal(SKColors.Red,bitmap.GetPixel(96,3));
    }
    [Fact] public async Task EmptyListEndsWithoutOverlayOrPassedAndKeepsPixelsOutsideVerdictBadge()
    {
        using var temp = new Scratch(); var p = Profile(); using var archive = new CaptureArchive(temp.Path, "SN", MotorDirection.Forward, "run-1", p);
        archive.Accept(Frames.Frame(p.Signal)); archive.Accept(Original(p, "scope-1")); archive.Accept(Boxes(p, "scope-1"));
        var result = await archive.Completion; Assert.True(result.Passed); Assert.Empty(result.Detection!.DisplayBoxes);
        using var bitmap = SKBitmap.Decode(result.OverlayImage); Assert.Equal(SKColors.White, bitmap.GetPixel(10,50));
    }
    [Fact] public void MissingListCannotBeConfusedWithEmptyList()
    {
        using var temp = new Scratch(); var p = Profile(); using var archive = new CaptureArchive(temp.Path, "SN", MotorDirection.Forward, "run-1", p);
        archive.Accept(Frames.Frame(p.Signal)); archive.Accept(Original(p, "scope-1"));
        var end = Boxes(p, "scope-1"); end.ClearPayload();
        Assert.Throws<InvalidDataException>(() => archive.Accept(end));
    }
    [Theory] [InlineData(false)] [InlineData(true)]
    public async Task ReceivedListWaitsForItsEndBoundaryAndIsAlreadySaved(bool typedEmptyEnd)
    {
        using var temp = new Scratch(); var p = Profile(); using var archive = new CaptureArchive(temp.Path, "SN", MotorDirection.Forward, "run-1", p);
        archive.Accept(Frames.Frame(p.Signal)); archive.Accept(Original(p, "scope-1"));
        var first = Boxes(p, "scope-1", DetectionReviewTests.Stutter(.1)); first.Scope.Ends = false; archive.Accept(first);
        string path = Path.Combine(archive.DirectoryPath, Path.GetFileName(archive.DirectoryPath) + ".json");
        using (var pending = JsonDocument.Parse(File.ReadAllBytes(path)))
        { Assert.False(pending.RootElement.GetProperty("complete").GetBoolean()); Assert.Single(pending.RootElement.GetProperty("rawBoxes").EnumerateArray()); }
        Assert.False(archive.Completion.IsCompleted);
        var end = first.Clone(); end.Sequence = 2; end.Scope.Starts = false; end.Scope.Ends = true; end.ClearPayload();
        if (typedEmptyEnd) end.Scalar = new Scalar();
        archive.Accept(end);
        Assert.True((await archive.Completion).Passed);
    }
    [Fact] public void EmptyBoxesCannotTurnAnIncompleteAcquisitionIntoSuccess()
    {
        using var temp = new Scratch(); var p = Profile(); using var archive = new CaptureArchive(temp.Path, "SN", MotorDirection.Forward, "run-1", p);
        var signal = Frames.Frame(p.Signal); signal.Signal.Samples.Clear(); archive.Accept(signal);
        archive.Accept(Original(p, "scope-1")); Assert.Throws<InvalidDataException>(() => archive.Accept(Boxes(p, "scope-1")));
    }
    [Fact] public void AuditWriteFailureCannotBeReportedAsSuccessfulDetection()
    {
        using var temp = new Scratch(); var p = Profile(); using var archive = new CaptureArchive(temp.Path, "SN", MotorDirection.Forward, "run-1", p);
        archive.Accept(Boxes(p, "scope-1"));
        string path = Path.Combine(archive.DirectoryPath, Path.GetFileName(archive.DirectoryPath) + ".json");
        using (var locked = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            archive.Accept(Frames.Frame(p.Signal));
            var error = Record.Exception(() => archive.Accept(Original(p, "scope-1")));
            Assert.True(error is IOException or UnauthorizedAccessException, error?.ToString() ?? "预期文件占用错误，但采集未报错");
            Assert.False(archive.Completion.IsCompletedSuccessfully);
        }
        archive.Fail(new IOException("模拟审计写入失败"));
        using var audit = JsonDocument.Parse(File.ReadAllBytes(path)); Assert.False(audit.RootElement.GetProperty("complete").GetBoolean());
    }
    [Fact] public void DifferentScopeAndWrongStationAreRejected()
    {
        using var temp = new Scratch(); var p = Profile(); using var archive = new CaptureArchive(temp.Path, "SN", MotorDirection.Forward, "run-1", p);
        archive.Accept(Frames.Frame(p.Signal));
        Assert.Throws<InvalidDataException>(() => archive.Accept(Boxes(p, "another-scope")));
        Assert.Throws<InvalidDataException>(() => archive.Accept(Boxes(Profile(StationId.B), "scope-1")));
    }
    [Fact] public void NewGenerationCannotReuseOldBoxList()
    {
        using var temp = new Scratch(); var p = Profile(); using var archive = new CaptureArchive(temp.Path, "SN", MotorDirection.Forward, "run-1", p);
        var first = Boxes(p, "scope-1"); first.Scope.Ends = false; archive.Accept(first);
        var end = first.Clone(); end.GenerationId = "new"; end.Scope.Starts = false; end.Scope.Ends = true; end.ClearPayload(); archive.Accept(end);
        archive.Accept(Frames.Frame(p.Signal)); Assert.Throws<InvalidDataException>(() => archive.Accept(Original(p, "scope-1")));
    }
    [Fact] public void ReceivedInvalidPayloadIsPreservedAsIncomplete()
    {
        using var temp = new Scratch(); var p = Profile(); using var archive = new CaptureArchive(temp.Path, "SN", MotorDirection.Reverse, "run-1", p);
        var frame = Boxes(p, "scope-1"); frame.Scalar.Text = "{\"boxes\":null}";
        var error = Assert.Throws<InvalidDataException>(() => archive.Accept(frame)); archive.Fail(error);
        string path = Path.Combine(archive.DirectoryPath, Path.GetFileName(archive.DirectoryPath) + ".json");
        using var audit = JsonDocument.Parse(File.ReadAllBytes(path)); Assert.False(audit.RootElement.GetProperty("complete").GetBoolean());
        Assert.Equal(frame.Scalar.Text, audit.RootElement.GetProperty("rawPayload").GetString());
    }
    [Fact] public void WrongImageDimensionsAreNotScaledSilently()
    {
        using var temp = new Scratch(); var p = Profile(); using var archive = new CaptureArchive(temp.Path, "SN", MotorDirection.Forward, "run-1", p);
        archive.Accept(Frames.Frame(p.Signal)); archive.Accept(Frames.Frame(p.Original));
        Assert.Throws<InvalidDataException>(() => archive.Accept(Boxes(p, "scope-1")));
    }
    [Theory] [InlineData("{}")] [InlineData("{\"boxes\":[],\"coordinates\":\"Pixels\"}")]
    [InlineData("{\"boxes\":[{\"x1\":0,\"y1\":0,\"x2\":1}],\"coordinates\":\"Normalized\"}")]
    public void DecoderRejectsMissingCoordinatesAndIncompleteCorners(string json)
    {
        var p = Profile(); var frame = Boxes(p, "scope-1"); frame.Scalar.Text = json;
        Assert.Throws<InvalidDataException>(() => new JsonDetectionBoxDecoder().Decode(frame, p.BoxOutput!));
    }
}
