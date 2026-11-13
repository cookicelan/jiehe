using System.Text.Json;
using Algocade.Workflow.Protocol;
using Jiehe.Algocade.Core;
using Jiehe.Algocade.Core.Models;
using Jiehe.Algocade.Infrastructure.Algocade;
using Jiehe.Algocade.Infrastructure.Archives;
using Jiehe.Algocade.Infrastructure.Audio;
using Jiehe.Algocade.Infrastructure.Persistence;
using Xunit;

namespace Jiehe.Algocade.Tests;

public sealed class InfrastructureTests
{
    [Fact] public async Task OlderConcurrentSnapshotCannotOverwriteNewerResult()
    {
        using var temp = new Scratch(); var cycle = new MotorCycle("cycle", "p", StationId.A, DateTimeOffset.Now, new());
        var older = cycle.Snapshot(); var newer = cycle.Snapshot() with { Verdict = "NG" };
        await using (var repository = new InspectionRepository(temp.Path))
        {
            repository.Enqueue(newer); repository.Enqueue(older);
            Assert.Equal("NG", Assert.Single(repository.Snapshot()).Verdict);
        }
        await using var restored = new InspectionRepository(temp.Path);
        Assert.Equal("NG", Assert.Single(await restored.ReadAsync()).Verdict);
    }
    [Fact] public async Task OrganizerRejectsTargetInsideSource()
    {
        using var temp = new Scratch(); var source = Path.Combine(temp.Path, "native", "run"); Directory.CreateDirectory(source);
        await File.WriteAllTextAsync(Path.Combine(source, "run.json"), "{}");
        await Assert.ThrowsAsync<InvalidDataException>(() => new ArchiveOrganizer(Path.Combine(temp.Path, "native"), Path.Combine(source, "nested")).OrganizeAsync(source));
        Assert.True(File.Exists(Path.Combine(source, "run.json")));
    }
    [Fact] public void StaticProtocolMatchesCurrentDeliveredContract()
    {
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "AlgocadeProject", "捷和电机.contract.json")));
        Assert.Equal(WorkflowContract.Hash, document.RootElement.GetProperty("contract_hash").GetString());
        var ids = document.RootElement.GetProperty("observations").EnumerateArray().Select(x => x.GetProperty("endpoint_id").GetString()).ToArray();
        Assert.All(WorkflowContract.ProductionEndpoints, x => Assert.Contains(x, ids));
        Assert.Equal(10, WorkflowContract.ProductionEndpoints.Distinct().Count());
        Assert.Equal(StationId.A, WorkflowContract.Station(WorkflowContract.ContinuousA));
        Assert.Equal(StationId.B, WorkflowContract.Station(WorkflowContract.SignalB));
    }
    [Fact] public async Task ProductionTransportConsumesBothContinuousStreamsAndBothCaptureChannels()
    {
        var fake = new FakeRuntime { Production = true };
        await using var client = new RealtimeAlgocadeClient(() => fake);
        var continuous = new List<SignalFrame>(); var captured = new List<CaptureFrame>();
        client.Continuous += value => { lock (continuous) continuous.Add(value); };
        client.Captured += value => { lock (captured) captured.Add(value); };
        await client.ConnectAsync();
        foreach (var endpoint in new[] { WorkflowContract.ContinuousA, WorkflowContract.ContinuousB })
        {
            var frame = Frames.Frame(WorkflowContract.Signal); frame.EndpointId = endpoint; frame.Scope.Kind = "run"; fake.Publish(frame);
        }
        await CoordinatorTests.Wait(() => { lock (continuous) return continuous.Count == 2; });
        await client.TriggerAsync();
        await CoordinatorTests.Wait(() => { lock (captured) return captured.Count == 8; });
        lock (captured) Assert.Contains(captured, x => x.Station == StationId.B && x.Part == CapturePart.Signal);
        Assert.Equal(10, fake.Calls.Count(x => x.StartsWith("subscribe:")));
        await client.DisconnectAsync(); Assert.Equal(1, fake.Disposals);
    }
    [Fact] public void AudioBufferIsBoundedAndDoesNotMutateCaptureInput()
    {
        var buffer = new AudioRingBuffer(); buffer.Configure(51200);
        var source = Enumerable.Range(0, 1024).Select(x => Math.Sin(x * .1)).ToArray(); var copy = source.ToArray();
        for (int i = 0; i < 1000; i++) buffer.Append(source);
        Assert.Equal(10240, buffer.BufferedSamples); Assert.Equal(copy, source);
        buffer.Reset(); var output = new float[1024]; buffer.Read(output, 0, output.Length);
        Assert.All(output, x => Assert.Equal(0, x));
    }
    [Fact] public void MutedAndNonfiniteSamplesCannotProduceInvalidAudio()
    {
        var buffer = new AudioRingBuffer(); buffer.Configure(51200); buffer.Volume = 0;
        buffer.Append([double.NaN, double.PositiveInfinity, 1e100, -1e100]);
        var output = new float[100]; buffer.Read(output, 0, output.Length);
        Assert.All(output, x => Assert.Equal(0, x));
    }
    [Fact] public async Task RepositoryUpdatesOneProductAndKeepsSameSecondProductsDistinct()
    {
        using var temp = new Scratch();
        var first = new MotorCycle("first", "p1", StationId.A, DateTimeOffset.Now, new());
        var second = new MotorCycle("second", "p2", StationId.B, first.Started, new());
        await using (var repository = new InspectionRepository(temp.Path))
        {
            Assert.True(repository.Enqueue(first.Snapshot())); Assert.True(repository.Enqueue(second.Snapshot()));
            Assert.True(repository.Enqueue(first.Snapshot())); Assert.Equal(2, repository.Snapshot().Count);
        }
        Assert.Equal(2, Directory.GetFiles(temp.Path, "*.json", SearchOption.AllDirectories).Length);
        await using var restored = new InspectionRepository(temp.Path); Assert.Equal(2, (await restored.ReadAsync()).Count);
    }
    [Fact] public void BusinessNamesNeverClaimOkBeforeJudgmentAndSanitizePathCharacters()
    {
        var cycle = new MotorCycle("id", "key", StationId.A, new DateTimeOffset(2026,10,16,14,30,25,TimeSpan.FromHours(8)), new("01/线", "A系列", "JH001"));
        var name = ArchiveNameBuilder.Direction(cycle.Snapshot(), MotorDirection.Reverse);
        Assert.StartsWith("未判定_01_线_A系列_JH001_20261016_143025_反转", name);
        Assert.DoesNotContain('/', name);
    }
    [Fact] public void SettingsRejectInvalidValuesAndRoundTripValidConfiguration()
    {
        using var temp = new Scratch(); var store = new SettingsStore(Path.Combine(temp.Path, "settings.json"));
        Assert.Throws<ArgumentException>(() => store.Save(new AppSettings { StorageRoot = "relative" }));
        Assert.Throws<ArgumentException>(() => store.Save(new AppSettings { StorageRoot = temp.Path, Volume = double.NaN }));
        var settings = new AppSettings { StorageRoot = temp.Path, Production = new("02线", "B", "M", false, 2) };
        store.Save(settings); Assert.Equal(settings, store.Load());
    }
    [Fact] public async Task OrganizerRejectsOutsideRootAndMovesOnlyClosedCommittedDirectory()
    {
        using var temp = new Scratch(); var root = Path.Combine(temp.Path, "native"); var target = Path.Combine(temp.Path, "final");
        var source = Path.Combine(root, "Run1"); Directory.CreateDirectory(source);
        await File.WriteAllTextAsync(Path.Combine(source, "run.json"), "{}"); await File.WriteAllBytesAsync(Path.Combine(source, "recording.tdms"), [1, 2, 3]);
        var organizer = new ArchiveOrganizer(root, target);
        await Assert.ThrowsAsync<InvalidDataException>(() => organizer.OrganizeAsync(temp.Path));
        var output = await organizer.OrganizeAsync(source);
        Assert.False(Directory.Exists(source)); Assert.Equal(new byte[] {1,2,3}, await File.ReadAllBytesAsync(Path.Combine(output, "recording.tdms")));
    }
    [Fact] public async Task OrganizerKeepsUncommittedDirectoryUntouched()
    {
        using var temp = new Scratch(); var source = Path.Combine(temp.Path, "native", "partial"); Directory.CreateDirectory(source);
        await File.WriteAllTextAsync(Path.Combine(source, "recording.tdms"), "unfinished");
        await Assert.ThrowsAsync<InvalidDataException>(() => new ArchiveOrganizer(Path.Combine(temp.Path, "native"), Path.Combine(temp.Path, "final")).OrganizeAsync(source));
        Assert.True(File.Exists(Path.Combine(source, "recording.tdms")));
    }
}
