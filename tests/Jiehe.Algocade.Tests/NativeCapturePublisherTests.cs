using System.Text.Json;
using Jiehe.Algocade.Core;
using Jiehe.Algocade.Infrastructure.Algocade;
using Jiehe.Algocade.Infrastructure.Compatibility;
using Xunit;

namespace Jiehe.Algocade.Tests;

public sealed class NativeCapturePublisherTests
{
    private static async Task FakeSplit(string source, string run, string endpoint, IReadOnlyList<CaptureResult> captures)
    {
        byte[] data = await File.ReadAllBytesAsync(source);
        foreach (var capture in captures)
        {
            string target = NativeTdmsSplitter.DataFile(capture);
            if (File.Exists(target))
            {
                if (!(await File.ReadAllBytesAsync(target)).SequenceEqual(data)) throw new IOException("output conflict");
            }
            else await File.WriteAllBytesAsync(target, data);
        }
    }
    private static async Task<(string Root, string Run, CaptureResult[] Captures)> Setup(Scratch temp)
    {
        string root = Path.Combine(temp.Path, "采集", ".暂存");
        string run = Path.Combine(root, "Run_test");
        Directory.CreateDirectory(Path.Combine(run, "image"));
        await File.WriteAllBytesAsync(Path.Combine(run, "recording.tdms"), "TDSm-synthetic-exact-copy"u8.ToArray());
        await File.WriteAllTextAsync(Path.Combine(run, "image", "test.agresult"), "image-package");
        var captures = new[] { MotorDirection.Forward, MotorDirection.Reverse }.Select(direction =>
        {
            string folder = Path.Combine(temp.Path, "采集", "20261106", "A工位", direction.ToString());
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "capture.json"), "{\"data_file\":null,\"complete\":true}");
            return new CaptureResult(direction, "run", "scope-" + direction, true, "", "", folder, 153600, 51200);
        }).ToArray();
        var events = captures.SelectMany((capture, index) => new[] { "ScopeStarted", "ScopeEnded" }.Select(kind => new
        {
            recordingId = WorkflowProfile.Left.Signal, scopeId = capture.ScopeId, kind,
            displayName = "触发采集 · CH1", scopeIndex = index
        }));
        await File.WriteAllTextAsync(Path.Combine(run, "run.json"), JsonSerializer.Serialize(new { runId = "run", recordingEvents = events }));
        return (root, run, captures);
    }

    [Theory][InlineData(false)][InlineData(true)]
    public async Task EveryCapturePublishesSameNamedDirectionFile(bool manifestPath)
    {
        using var temp = new Scratch();var setup = await Setup(temp);
        byte[] tdms = await File.ReadAllBytesAsync(Path.Combine(setup.Run, "recording.tdms"));
        await NativeCapturePublisher.PublishAsync(setup.Root, manifestPath ? Path.Combine(setup.Run,"run.json") : setup.Run,
            "run", WorkflowProfile.Left, setup.Captures, FakeSplit);
        Assert.False(Directory.Exists(setup.Run));
        foreach (var capture in setup.Captures)
        {
            Assert.Equal(tdms, await File.ReadAllBytesAsync(NativeTdmsSplitter.DataFile(capture)));
            Assert.False(File.Exists(Path.Combine(capture.Directory, "run.json")));
            Assert.False(Directory.Exists(Path.Combine(capture.Directory, "image")));
            using var reference = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(capture.Directory,"native-archive.json")));
            Assert.Equal("CH0", reference.RootElement.GetProperty("channel").GetString());
            Assert.Equal("触发采集 · CH1", reference.RootElement.GetProperty("source_channel_display_name").GetString());
            Assert.Equal(Path.GetFileName(NativeTdmsSplitter.DataFile(capture)), reference.RootElement.GetProperty("data_file").GetString());
            Assert.Equal(capture.ScopeId, reference.RootElement.GetProperty("scope_id").GetString());
            using var manifest = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(capture.Directory,"capture.json")));
            Assert.True(manifest.RootElement.GetProperty("native_archive_complete").GetBoolean());
        }
    }
    [Theory][InlineData("missing")][InlineData("run")][InlineData("scope")][InlineData("conflict")]
    public async Task FailurePreservesNativeSourceAndExistingCaptureFiles(string fault)
    {
        using var temp = new Scratch();var setup = await Setup(temp);
        string sentinel = NativeTdmsSplitter.DataFile(setup.Captures[0]);
        await File.WriteAllTextAsync(sentinel, "existing-data");
        string runId = fault == "run" ? "wrong-run" : "run";
        if (fault == "missing") File.Delete(Path.Combine(setup.Run, "recording.tdms"));
        var captures = setup.Captures;
        if (fault == "scope") captures = [captures[0] with { ScopeId = "missing-scope" }, captures[1]];
        await Assert.ThrowsAsync<IOException>(() => NativeCapturePublisher.PublishAsync(setup.Root, setup.Run,runId,WorkflowProfile.Left,captures, FakeSplit));
        Assert.True(Directory.Exists(setup.Run));Assert.Equal("existing-data",await File.ReadAllTextAsync(sentinel));
        Assert.False(File.Exists(Path.Combine(setup.Captures[1].Directory,"native-archive.json")));
    }
    [Fact] public async Task RetryingAfterPartialCopyCompletesAllCaptures()
    {
        using var temp = new Scratch();var setup = await Setup(temp);
        File.Copy(Path.Combine(setup.Run,"recording.tdms"),NativeTdmsSplitter.DataFile(setup.Captures[0]));
        await NativeCapturePublisher.PublishAsync(setup.Root,setup.Run,"run",WorkflowProfile.Left,setup.Captures, FakeSplit);
        Assert.False(Directory.Exists(setup.Run));
        Assert.All(setup.Captures,c=>Assert.True(File.Exists(Path.Combine(c.Directory,"native-archive.json"))));
    }
    [Theory][InlineData(true)][InlineData(false)]
    public async Task StagingRootOrOutsideFolderCannotBeDeleted(bool outside)
    {
        using var temp = new Scratch();var setup = await Setup(temp);
        await Assert.ThrowsAsync<IOException>(()=>NativeCapturePublisher.PublishAsync(setup.Root,
            outside ? temp.Path : setup.Root,"run",WorkflowProfile.Left,setup.Captures, FakeSplit));
        Assert.True(Directory.Exists(setup.Run));
    }
}
