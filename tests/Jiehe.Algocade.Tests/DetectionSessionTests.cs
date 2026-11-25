using System.Text.Json;
using Algocade.Workflow.Protocol;
using Jiehe.Algocade.Core;
using Jiehe.Algocade.Core.Models;
using Jiehe.Algocade.Infrastructure.Logging;
using Xunit;

namespace Jiehe.Algocade.Tests;

public sealed class DetectionSessionTests
{
    [Theory] [InlineData(StationId.A)] [InlineData(StationId.B)]
    public async Task NewEndpointUsesExistingSessionAndAlternatesScopesWithoutLegacyOutputs(StationId station)
    {
        using var temp = new Scratch(); var p = DetectionArchiveTests.Profile(station);
        var fake = new FakeRuntime { Profile = p };
        fake.CaptureFrameFactory = (endpoint, scope) => endpoint == p.BoxOutput!.EndpointId
            ? DetectionArchiveTests.Boxes(p, scope, scope == "scope-1" ? [DetectionReviewTests.Stutter(.1)] : [DetectionReviewTests.Stutter(.1), DetectionReviewTests.Stutter(.6)])
            : endpoint == p.Original ? DetectionArchiveTests.Original(p, scope) : Frames.Frame(endpoint, scope);
        await using var session = new WorkflowSession(fake, _ => { }, p);
        await session.StartAsync();
        var forward = await session.CaptureAsync("OK_型号_系列_产线_20261125_120000", MotorDirection.Forward, temp.Path, CancellationToken.None);
        var reverse = await session.CaptureAsync("OK_型号_系列_产线_20261125_120000", MotorDirection.Reverse, temp.Path, CancellationToken.None);
        Assert.True(forward.Passed); Assert.False(reverse.Passed);
        Assert.Equal("scope-1", forward.ScopeId); Assert.Equal("scope-2", reverse.ScopeId);
        Assert.NotEqual(forward.DetectionJson, reverse.DetectionJson);
        var reportErrors = new System.Collections.Concurrent.ConcurrentQueue<string>();
        await using (var report = new DailyInspectionReport(reportErrors.Enqueue))
        {
            var context = new StationReportContext(temp.Path, new DateTimeOffset(2026,11,25,12,0,0,TimeSpan.FromHours(8)), new(), "检测样例");
            report.Record(new(new("cycle-1", station, forward, reverse) { Report = context }, new(true, -.5, "高置信OK"), 1));
            await report.FlushAsync();
            var row = DailyInspectionReportTests.Cells(DailyInspectionReportTests.Workbook(temp, "20261125"))[1];
            Assert.Equal("NG", row["J"]); Assert.Equal("OK", row["K"]); Assert.Equal("NG", row["L"]); Assert.Equal("NG", row["G"]);
            Assert.Empty(reportErrors);
        }
        Assert.Contains("subscribe:" + p.BoxOutput!.EndpointId, fake.Calls);
        Assert.DoesNotContain("subscribe:" + p.Overlay, fake.Calls); Assert.DoesNotContain("subscribe:" + p.Prediction, fake.Calls);
        await session.CloseAsync();
    }
    [Fact] public void ConfigurationIsOptInAndRequiresBothStationsAndExplicitRules()
    {
        using var temp = new Scratch(); var legacy = WorkflowProfile.Left;
        Assert.Same(legacy, DetectionPipelineConfiguration.Resolve(temp.Path, legacy));
        string path = Path.Combine(temp.Path, "detection-pipeline.json");
        File.WriteAllText(path, "{\"enabled\":false,\"stations\":[]}");
        Assert.Same(legacy, DetectionPipelineConfiguration.Resolve(temp.Path, legacy));
        File.WriteAllText(path, "{\"enabled\":true,\"stations\":[]}");
        Assert.Throws<InvalidDataException>(() => DetectionPipelineConfiguration.Resolve(temp.Path, legacy));
        var entries = new[] { StationId.A, StationId.B }.Select(s => new { station = s, workflow = WorkflowProfile.For(s).Workflow,
            contractHash = new string('a', 64), output = DetectionArchiveTests.Profile(s).BoxOutput }).ToArray();
        File.WriteAllText(path, JsonSerializer.Serialize(new { enabled = true, stations = entries }, JsonDetectionBoxDecoder.JsonOptions));
        var updated = DetectionPipelineConfiguration.Resolve(temp.Path, legacy);
        Assert.NotNull(updated.BoxOutput); Assert.Equal(new string('a', 64), updated.Hash);
        Assert.DoesNotContain(updated.Overlay, updated.ObservationIds);
    }
    [Fact] public void InvalidThresholdsFailBeforeCapture()
    {
        using var temp = new Scratch(); var p = DetectionArchiveTests.Profile();
        p = p with { BoxOutput = p.BoxOutput! with { Rules = DetectionReviewTests.Rules with { CalibrationId = "" } } };
        Assert.Throws<ArgumentException>(() => new CaptureArchive(temp.Path, "SN", MotorDirection.Forward, "run-1", p));
        Assert.Empty(Directory.GetFileSystemEntries(temp.Path));
    }
    [Fact] public async Task BenchCompletionTimingIncludesHostReviewWithoutWaitingForFourthEndpoint()
    {
        using var temp = new Scratch(); var p = DetectionArchiveTests.Profile(); var fake = new FakeRuntime { Profile = p };
        fake.CaptureFrameFactory = (endpoint, scope) => endpoint == p.BoxOutput!.EndpointId ? DetectionArchiveTests.Boxes(p, scope)
            : endpoint == p.Original ? DetectionArchiveTests.Original(p, scope) : Frames.Frame(endpoint, scope);
        await using var client = new BenchClient(temp.Path, temp.Path, p, transport: fake, audio: new MemoryAudio());
        await client.ConnectAsync(CancellationToken.None);
        var result = await client.CaptureAsync("SN", MotorDirection.Reverse, CancellationToken.None);
        Assert.True(result.Passed); Assert.NotNull(client.LastTiming!.AnalysisCompleteMs);
        Assert.True(client.LastTiming.AnalysisCompleteMs >= client.LastTiming.TriggerToWaveformMs);
        Assert.True(client.LastTiming.CompleteAndFlushMs >= client.LastTiming.AnalysisCompleteMs);
    }
    private sealed class PausedDecoder(TaskCompletionSource entered, ManualResetEventSlim release) : IDetectionBoxDecoder
    {
        public DetectionBoxPayload Decode(DataUpdate update, DetectionBoxContract contract)
        {
            entered.TrySetResult();
            if (!release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("合成解码暂停超时");
            return new JsonDetectionBoxDecoder().Decode(update, contract);
        }
    }
    [Fact] public async Task SlowBoxProcessingDoesNotBlockContinuousListeningCallback()
    {
        using var temp = new Scratch(); var p = DetectionArchiveTests.Profile(); var fake = new FakeRuntime { Profile = p };
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim(); var decoder = new PausedDecoder(entered, release);
        var heard = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fake.CaptureFrameFactory = (endpoint, scope) => endpoint == p.BoxOutput!.EndpointId ? DetectionArchiveTests.Boxes(p, scope)
            : endpoint == p.Original ? DetectionArchiveTests.Original(p, scope) : Frames.Frame(endpoint, scope);
        await using var session = new WorkflowSession(fake, update => { if(update.EndpointId == p.Continuous)heard.TrySetResult(); }, p,
            (root, serial, direction, run, profile) => new CaptureArchive(root, serial, direction, run, profile, boxDecoder: decoder));
        await session.StartAsync();
        var capture = session.CaptureAsync("SN", MotorDirection.Forward, temp.Path, CancellationToken.None);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            fake.Publish(new DataUpdate { RunId = "run-1", EndpointId = p.Continuous, Sequence = 1, GenerationId = "live", Mode = UpdateMode.Replace,
                Signal = new SignalBatch { SampleRateHz = 1000, Measurement = new Measurement { Unit = "g" } } });
            await heard.Task.WaitAsync(TimeSpan.FromSeconds(2)); Assert.False(capture.IsCompleted);
        }
        finally { release.Set(); }
        Assert.True((await capture).Passed);
        await session.CloseAsync();
    }
}
