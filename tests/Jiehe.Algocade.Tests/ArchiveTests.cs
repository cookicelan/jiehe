using System.Text.Json;
using Algocade.Workflow.Protocol;
using Jiehe.Algocade.Core;
using SkiaSharp;
using Xunit;

namespace Jiehe.Algocade.Tests;

public sealed class ArchiveTests
{
    [Theory] [InlineData(true)] [InlineData(false)]
    public async Task ScopeWaitsForAllEndpointsAndPersistsActualBoolean(bool passed)
    {
        using var temp = new Scratch();
        using var archive = new CaptureArchive(temp.Path, "SN001", MotorDirection.Forward, "run-1");
        foreach (var endpoint in new[] { WorkflowContract.Passed, WorkflowContract.Overlay, WorkflowContract.Original })
            archive.Accept(Frames.Frame(endpoint, passed: passed));
        Assert.False(archive.Completion.IsCompleted);
        archive.Accept(Frames.Frame(WorkflowContract.Signal));
        var result = await archive.Completion;
        Assert.Equal(passed, result.Passed); Assert.Equal(6, result.Samples);
        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(result.Directory, "capture.json")));
        Assert.True(manifest.RootElement.GetProperty("complete").GetBoolean());
        Assert.Equal(passed, manifest.RootElement.GetProperty("passed").GetBoolean());
        using var bitmap = SKBitmap.Decode(result.OriginalImage);
        Assert.Equal(SKColors.Red, bitmap.GetPixel(0, 0)); Assert.Equal(SKColors.Green.WithGreen(255), bitmap.GetPixel(1, 0));
        Assert.Equal(SKColors.Blue, bitmap.GetPixel(0, 1)); Assert.Equal(SKColors.White, bitmap.GetPixel(1, 1));
    }
    [Fact] public void MissingScalarIsNotFalse()
    {
        using var temp = new Scratch(); using var archive = new CaptureArchive(temp.Path, "SN", MotorDirection.Forward, "run-1");
        foreach (var endpoint in WorkflowContract.Endpoints.Where(x => x != WorkflowContract.Passed)) archive.Accept(Frames.Frame(endpoint));
        var missing = Frames.Frame(WorkflowContract.Passed); missing.Scalar = new Scalar();
        Assert.Throws<InvalidDataException>(() => archive.Accept(missing));
    }
    [Fact] public void ShortCaptureIsNeverComplete()
    {
        using var temp = new Scratch(); using var archive = new CaptureArchive(temp.Path, "SN", MotorDirection.Forward, "run-1");
        var signal = Frames.Frame(WorkflowContract.Signal); signal.Signal.Samples.RemoveAt(0); signal.Signal.Samples.RemoveAt(0);
        archive.Accept(signal);
        archive.Accept(Frames.Frame(WorkflowContract.Original)); archive.Accept(Frames.Frame(WorkflowContract.Overlay));
        Assert.Throws<InvalidDataException>(() => archive.Accept(Frames.Frame(WorkflowContract.Passed)));
    }
    [Fact] public void MissingStartAndCrossScopeAreRejected()
    {
        using var temp = new Scratch(); using var archive = new CaptureArchive(temp.Path, "SN", MotorDirection.Forward, "run-1");
        archive.Accept(Frames.Frame(WorkflowContract.Signal));
        Assert.Throws<InvalidDataException>(() => archive.Accept(Frames.Frame(WorkflowContract.Original, "wrong")));
    }
    [Fact] public void FailPersistsIncompleteMarker()
    {
        using var temp = new Scratch(); using var archive = new CaptureArchive(temp.Path, "SN", MotorDirection.Forward, "run-1");
        archive.Accept(Frames.Frame(WorkflowContract.Signal)); archive.Fail(new IOException("测试中断"));
        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(archive.DirectoryPath, "capture.json")));
        Assert.False(manifest.RootElement.GetProperty("complete").GetBoolean());
        Assert.Equal("测试中断", manifest.RootElement.GetProperty("reason").GetString());
    }
    [Fact] public void RepeatedSnCannotOverwriteExistingCapture()
    {
        using var temp = new Scratch(); using var one = new CaptureArchive(temp.Path, "../SN", MotorDirection.Forward, "run-1");
        using var two = new CaptureArchive(temp.Path, "../SN", MotorDirection.Forward, "run-1");
        Assert.NotEqual(one.DirectoryPath, two.DirectoryPath); Assert.StartsWith(temp.Path, Path.GetFullPath(one.DirectoryPath));
    }
    [Fact] public void InvalidImageStrideFails()
    {
        using var temp = new Scratch(); var image = Frames.Frame(WorkflowContract.Original).Image; image.Stride = 7;
        Assert.Throws<InvalidDataException>(() => ImageFile.WritePng(image, Path.Combine(temp.Path, "bad.png")));
    }
    [Fact] public void BgraStrideIsDecodedCorrectly()
    {
        using var temp = new Scratch(); var image = Frames.Frame(WorkflowContract.Original).Image; image.PixelFormat = "Bgra32";
        var path = Path.Combine(temp.Path, "bgra.png"); ImageFile.WritePng(image, path);
        using var bitmap = SKBitmap.Decode(path); Assert.Equal(SKColors.Blue, bitmap.GetPixel(0, 0)); Assert.Equal(SKColors.Red, bitmap.GetPixel(0, 1));
    }
    [Fact] public void UnwritableArchiveIsNotSuccessful()
    {
        using var temp = new Scratch(); var file = Path.Combine(temp.Path, "file"); File.WriteAllText(file, "reserved");
        Assert.ThrowsAny<IOException>(() => new CaptureArchive(file, "SN", MotorDirection.Forward, "run-1"));
    }
    [Fact] public void NewGenerationCannotReusePreviousImage()
    {
        using var temp = new Scratch(); using var archive = new CaptureArchive(temp.Path, "SN", MotorDirection.Forward, "run-1");
        var first = Frames.Frame(WorkflowContract.Original); first.Scope.Ends = false; archive.Accept(first);
        var emptyGeneration = first.Clone(); emptyGeneration.ClearPayload(); emptyGeneration.GenerationId = "new-generation";
        emptyGeneration.Sequence = 2; emptyGeneration.Scope.Starts = false; emptyGeneration.Scope.Ends = true; archive.Accept(emptyGeneration);
        archive.Accept(Frames.Frame(WorkflowContract.Signal)); archive.Accept(Frames.Frame(WorkflowContract.Overlay));
        Assert.Throws<InvalidDataException>(() => archive.Accept(Frames.Frame(WorkflowContract.Passed)));
    }
    [Fact] public async Task AppendedBatchesAndEmptyEndBoundaryCompleteOneThreeSecondCapture()
    {
        using var temp = new Scratch(); using var archive = new CaptureArchive(temp.Path, "SN", MotorDirection.Forward, "run-1");
        var first = Frames.Frame(WorkflowContract.Signal); first.Signal.Samples.Clear(); first.Signal.Samples.Add([1.0, -2, 3]); first.Scope.Ends = false;
        archive.Accept(first);
        var second = first.Clone(); second.Sequence = 2; second.Scope.Starts = false; second.Mode = UpdateMode.Append; second.AppendKind = AppendKind.Samples;
        second.Signal.StartSampleIndex = 6; second.Signal.StartTimeSeconds = 3; second.Signal.Samples.Clear(); second.Signal.Samples.Add([-4.0, 5, -6]); archive.Accept(second);
        var end = second.Clone(); end.Sequence = 3; end.ClearPayload(); end.Scope.Ends = true; archive.Accept(end);
        foreach (var endpoint in WorkflowContract.Endpoints.Where(x => x != WorkflowContract.Signal)) archive.Accept(Frames.Frame(endpoint));
        Assert.Equal(6, (await archive.Completion).Samples);
    }
    [Fact] public void MissingStartBoundaryIsRejected()
    {
        using var temp = new Scratch(); using var archive = new CaptureArchive(temp.Path, "SN", MotorDirection.Forward, "run-1");
        var frame = Frames.Frame(WorkflowContract.Signal); frame.Scope.Starts = false;
        Assert.Throws<InvalidDataException>(() => archive.Accept(frame));
    }
}
