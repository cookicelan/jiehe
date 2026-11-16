using Jiehe.Algocade.Core;
using Jiehe.Algocade.Core.Models;
using Jiehe.Algocade.Core.Services;
using Xunit;

namespace Jiehe.Algocade.Tests;

public sealed class CoordinatorTests
{
    [Fact] public async Task AnalysisBacklogIsBoundedWithoutRefusingNewListeningWindows()
    {
        svm.Hook = async ct => { await Task.Delay(Timeout.Infinite, ct); return new SvmResult(true); };
        await using var service = await Create();
        for (int i = 0; i < 24; i++)
        {
            var station = i % 2 == 0 ? StationId.A : StationId.B; var key = "cycle-" + i;
            await Send(service, station, PlcEventKind.ProductArrived, key);
            await Send(service, station, PlcEventKind.ForwardStarted, key); acquisition.EmitContinuous(station);
            await Send(service, station, PlcEventKind.ReverseStarted, key); await Send(service, station, PlcEventKind.TestEnded, key);
        }
        Assert.Equal(48, acquisition.Triggers); Assert.Equal(24, audio.Heard.Count);
        Assert.Contains(repository.Records.Values, x => x.Error?.Contains("积压") == true && x.Verdict == "未判定");
    }
    [Fact] public async Task StabilityStateIsFrozenAtCaptureStartWithoutGatingIt()
    {
        await acquisition.ConnectAsync(); var status = "未平稳";
        await using var service = new InspectionCoordinator(acquisition, audio, svm, repository, stability: _ => status);
        await Send(service, StationId.A, PlcEventKind.ProductArrived); await Send(service, StationId.A, PlcEventKind.ForwardStarted);
        status = "平稳";
        Assert.Equal("未平稳", service.GetCurrent(StationId.A)!.Snapshot().Forward!.StabilityAtStart);
        Assert.True(service.GetCurrent(StationId.A)!.Forward.WaveformComplete);
    }
    [Fact] public async Task UnstableContinuousSignalCannotGateFormalCapture()
    {
        await using var service = await Create();
        await Send(service, StationId.A, PlcEventKind.ProductArrived);
        acquisition.EmitContinuous(StationId.A, value: 4);
        await Send(service, StationId.A, PlcEventKind.ForwardStarted);
        Assert.True(service.GetCurrent(StationId.A)!.Forward.WaveformComplete);
        Assert.Equal(StationId.A, audio.SelectedStation);
    }
    [Fact] public async Task StaleEndForAnotherStationCannotMuteCurrentListening()
    {
        await using var service = await Create();
        await Send(service, StationId.A, PlcEventKind.ProductArrived); await Send(service, StationId.A, PlcEventKind.ForwardStarted);
        await Send(service, StationId.A, PlcEventKind.ReverseStarted); await Send(service, StationId.A, PlcEventKind.TestEnded);
        await Send(service, StationId.B, PlcEventKind.ProductArrived, "b"); await Send(service, StationId.B, PlcEventKind.ForwardStarted, "b");
        await Send(service, StationId.A, PlcEventKind.TestEnded);
        Assert.Equal(StationId.B, audio.SelectedStation);
    }
    private readonly MemoryAcquisition acquisition = new();
    private readonly MemoryAudio audio = new();
    private readonly MemorySvm svm = new();
    private readonly MemoryRepository repository = new();
    private ulong sequence;
    private Task Send(InspectionCoordinator service, StationId station, PlcEventKind kind, string key = "product-1", bool full = true)
        => service.HandlePlcAsync(new("plc-test", ++sequence, station, kind, key), new(FullAnalysis: full));
    private async Task<InspectionCoordinator> Create()
    { await acquisition.ConnectAsync(); return new(acquisition, audio, svm, repository); }

    [Fact] public async Task AudioCoversForwardGapReverseButNeverIdleOrOtherStation()
    {
        await using var service = await Create();
        acquisition.EmitContinuous(StationId.A); Assert.Empty(audio.Heard);
        await Send(service, StationId.A, PlcEventKind.ProductArrived);
        await Send(service, StationId.A, PlcEventKind.ForwardStarted);
        acquisition.EmitContinuous(StationId.A); acquisition.EmitContinuous(StationId.B);
        await Send(service, StationId.A, PlcEventKind.Changeover);
        acquisition.EmitContinuous(StationId.A);
        await Send(service, StationId.A, PlcEventKind.ReverseStarted);
        acquisition.EmitContinuous(StationId.A);
        await Send(service, StationId.A, PlcEventKind.TestEnded);
        acquisition.EmitContinuous(StationId.A);
        Assert.Equal(3, audio.Heard.Count); Assert.All(audio.Heard, x => Assert.Equal(StationId.A, x.Station)); Assert.Null(audio.SelectedStation);
    }
    [Fact] public async Task MissingImagesAndSlowSvmNeverBlockReverseOrNextStation()
    {
        var unblock = new TaskCompletionSource<SvmResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        svm.Hook = ct => unblock.Task.WaitAsync(ct);
        await using var service = await Create();
        await Send(service, StationId.A, PlcEventKind.ProductArrived);
        await Send(service, StationId.A, PlcEventKind.ForwardStarted);
        await Send(service, StationId.A, PlcEventKind.ReverseStarted).WaitAsync(TimeSpan.FromSeconds(1));
        var old = service.GetCurrent(StationId.A)!;
        await Send(service, StationId.A, PlcEventKind.TestEnded);
        await Send(service, StationId.B, PlcEventKind.ProductArrived, "product-2");
        await Send(service, StationId.B, PlcEventKind.ForwardStarted, "product-2").WaitAsync(TimeSpan.FromSeconds(1));
        acquisition.EmitContinuous(StationId.B); acquisition.EmitContinuous(StationId.A);
        acquisition.EmitImages(StationId.A, "scope-1"); acquisition.EmitImages(StationId.A, "scope-2");
        Assert.Equal("分析中", old.Verdict); Assert.Equal(StationId.B, audio.SelectedStation); Assert.Equal(3, acquisition.Triggers);
        unblock.TrySetResult(new(true, -.1)); await Wait(() => old.Svm is not null);
        Assert.Equal("OK", old.Verdict); Assert.Equal("product-2", service.GetCurrent(StationId.B)!.CycleKey);
        Assert.Equal("检测中", service.GetCurrent(StationId.B)!.Verdict);
    }
    [Fact] public async Task LateResultsDoNotOverwriteNewProductOnSameStation()
    {
        await using var service = await Create();
        await Send(service, StationId.A, PlcEventKind.ProductArrived);
        await Send(service, StationId.A, PlcEventKind.ForwardStarted);
        await Send(service, StationId.A, PlcEventKind.ReverseStarted);
        await Send(service, StationId.A, PlcEventKind.TestEnded);
        var old = service.GetCurrent(StationId.A)!;
        await Send(service, StationId.A, PlcEventKind.ProductArrived, "next");
        acquisition.EmitImages(StationId.A, "scope-1", false); acquisition.EmitImages(StationId.A, "scope-2");
        await Wait(() => old.Svm is not null);
        Assert.Equal("NG", old.Verdict); Assert.Equal("next", service.GetCurrent(StationId.A)!.CycleKey);
        Assert.Null(service.GetCurrent(StationId.A)!.Forward.ImagePassed);
    }
    [Fact] public async Task InactiveChannelNgDoesNotContaminateActiveProduct()
    {
        await using var service = await Create();
        await Send(service, StationId.B, PlcEventKind.ProductArrived);
        await Send(service, StationId.B, PlcEventKind.ForwardStarted);
        acquisition.EmitImages(StationId.A, "scope-1", false); acquisition.EmitImages(StationId.B, "scope-1", true);
        Assert.True(service.GetCurrent(StationId.B)!.Forward.ImagePassed); Assert.Null(service.GetCurrent(StationId.A));
    }
    [Fact] public async Task IdenticalPlcRequestIsAcknowledgedWithoutDuplicateTrigger()
    {
        await using var service = await Create();
        await Send(service, StationId.A, PlcEventKind.ProductArrived);
        var request = new PlcEvent("plc-test", ++sequence, StationId.A, PlcEventKind.ForwardStarted, "product-1");
        await service.HandlePlcAsync(request, new()); await service.HandlePlcAsync(request, new());
        Assert.Equal(1, acquisition.Triggers);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.HandlePlcAsync(request with { Station = StationId.B }, new()));
    }
    [Fact] public async Task WrongCycleCannotSwitchAudioOrStartCapture()
    {
        await using var service = await Create(); await Send(service, StationId.A, PlcEventKind.ProductArrived);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Send(service, StationId.A, PlcEventKind.ForwardStarted, "other"));
        Assert.Null(audio.SelectedStation); Assert.Equal(0, acquisition.Triggers);
    }
    [Fact] public async Task ShortWaveformInvalidatesRunButDoesNotInventOk()
    {
        acquisition.AutoSamples = false; await using var service = await Create();
        await Send(service, StationId.A, PlcEventKind.ProductArrived); await Send(service, StationId.A, PlcEventKind.ForwardStarted);
        acquisition.EmitSamples(StationId.A, "short", [1, 2], 2);
        Assert.Equal("未判定", service.GetCurrent(StationId.A)!.Verdict);
        await Assert.ThrowsAnyAsync<Exception>(() => service.GetCurrent(StationId.A)!.Forward.WaveformReady.Task);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Send(service, StationId.A, PlcEventKind.ReverseStarted));
    }
    [Fact] public async Task LostTriggerReplyDisconnectsAndMutesInsteadOfRebinding()
    {
        acquisition.LoseReply = true; await using var service = await Create();
        await Send(service, StationId.A, PlcEventKind.ProductArrived);
        await Assert.ThrowsAsync<IOException>(() => Send(service, StationId.A, PlcEventKind.ForwardStarted));
        Assert.Equal(1, acquisition.Triggers); Assert.False(acquisition.IsReady); Assert.Null(audio.SelectedStation);
        Assert.Equal("未判定", service.GetCurrent(StationId.A)!.Verdict);
    }
    [Fact] public async Task CaptureOnlyModeStillDisplaysImagesAndDoesNotRunSvmOrReportOk()
    {
        await using var service = await Create();
        await Send(service, StationId.A, PlcEventKind.ProductArrived, full: false);
        await Send(service, StationId.A, PlcEventKind.ForwardStarted, full: false);
        await Send(service, StationId.A, PlcEventKind.ReverseStarted, full: false);
        acquisition.EmitImages(StationId.A, "scope-1"); acquisition.EmitImages(StationId.A, "scope-2");
        await Send(service, StationId.A, PlcEventKind.TestEnded, full: false);
        Assert.NotNull(service.GetCurrent(StationId.A)!.Forward.Overlay); Assert.Equal("仅采集", service.GetCurrent(StationId.A)!.Verdict); Assert.Equal(0, svm.Calls);
    }
    [Fact] public async Task StorageQueueFailureDoesNotBlockListeningOrCapture()
    {
        repository.Accept = false; await using var service = await Create();
        await Send(service, StationId.A, PlcEventKind.ProductArrived); await Send(service, StationId.A, PlcEventKind.ForwardStarted);
        acquisition.EmitContinuous(StationId.A); Assert.Single(audio.Heard);
        await Send(service, StationId.A, PlcEventKind.ReverseStarted); Assert.Equal(2, acquisition.Triggers);
    }
    [Fact] public async Task EmptyPredictionEndKeepsEarlierBoolean()
    {
        await using var service = await Create(); await Send(service, StationId.A, PlcEventKind.ProductArrived); await Send(service, StationId.A, PlcEventKind.ForwardStarted);
        acquisition.Emit(new(StationId.A, acquisition.RunId, "scope-1", CapturePart.Prediction, true, false, Passed: true));
        acquisition.Emit(new(StationId.A, acquisition.RunId, "scope-1", CapturePart.Prediction, false, true));
        Assert.True(service.GetCurrent(StationId.A)!.Forward.ImagePassed);
    }
    [Fact] public async Task SvmFailureIsUnjudgedAndDoesNotMuteNextStation()
    {
        svm.Hook = _ => throw new IOException("model unavailable"); await using var service = await Create();
        await Send(service, StationId.A, PlcEventKind.ProductArrived); await Send(service, StationId.A, PlcEventKind.ForwardStarted); await Send(service, StationId.A, PlcEventKind.ReverseStarted); await Send(service, StationId.A, PlcEventKind.TestEnded);
        await Wait(() => service.GetCurrent(StationId.A)!.Svm is not null); Assert.Equal("未判定", service.GetCurrent(StationId.A)!.Verdict);
        await Send(service, StationId.B, PlcEventKind.ProductArrived, "b"); await Send(service, StationId.B, PlcEventKind.ForwardStarted, "b");
        Assert.Equal(StationId.B, audio.SelectedStation);
    }
    [Theory] [InlineData(0, true)] [InlineData(.4, false)] [InlineData(double.NaN, false)]
    public void StabilityIsASeparateMeasurement(double value, bool expected)
        => Assert.Equal(expected, StabilityMonitor.Evaluate(Enumerable.Repeat(value, 30).ToArray(), 10, 100));
    internal static async Task Wait(Func<bool> condition)
    { using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3)); while (!condition()) await Task.Delay(5, timeout.Token); }
}
