using Jiehe.Algocade.Core;
using Xunit;

namespace Jiehe.Algocade.Tests;

public sealed class SessionTests
{
    [Fact] public async Task IdleConnectionDoesNotPrepareOrSubscribeAndStartReusesConnection()
    {
        var fake=new FakeRuntime();await using var session=new WorkflowSession(fake);
        Task connection=session.ConnectIdleAsync();Assert.Same(connection,session.ConnectIdleAsync());await connection;
        Assert.True(session.IsConnected);Assert.False(session.IsReady);Assert.Equal("",session.RunId);
        Assert.Equal(new[]{"connect"},fake.Calls.ToArray());
        Task start=session.StartAsync();Assert.Same(start,session.StartAsync());await start;
        Assert.True(session.IsReady);Assert.Equal(1,fake.Calls.Count(x=>x=="connect"));Assert.Equal(1,fake.Calls.Count(x=>x=="prepare"));
        var calls=fake.Calls.ToArray();int started=Array.IndexOf(calls,"start");
        Assert.All(fake.ObservationIds,id=>Assert.InRange(Array.IndexOf(calls,"subscribe:"+id),0,started-1));
        await session.CloseAsync();Assert.Equal(1,fake.Disposals);
    }
    [Fact] public async Task ClosingIdleConnectionDoesNotSendRunStopOrReleaseAndCannotStartLater()
    {
        var fake=new FakeRuntime();await using var session=new WorkflowSession(fake);await session.ConnectIdleAsync();
        Task close=session.CloseAsync();Assert.Same(close,session.CloseAsync());await close;
        Assert.Equal(new[]{"connect","dispose"},fake.Calls.ToArray());Assert.False(session.IsConnected);Assert.False(session.IsReady);
        Assert.Throws<InvalidOperationException>(()=>{_ = session.StartAsync();});Assert.Equal(1,fake.Disposals);
    }
    [Fact] public async Task ClosingPendingIdleConnectionCancelsHandshakeWithoutStartingChannels()
    {
        var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fake=new FakeRuntime{ConnectHook=async ct=>{entered.SetResult();await Task.Delay(Timeout.Infinite,ct);}};
        await using var session=new WorkflowSession(fake);Task connection=session.ConnectIdleAsync();await entered.Task;
        await session.CloseAsync().WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>connection);
        Assert.Equal(new[]{"connect","dispose"},fake.Calls.ToArray());Assert.False(session.IsReady);
    }
    [Fact] public async Task TwoDirectionsShareRunUseDifferentScopesAndAnyNgMakesOverallNg()
    {
        using var temp = new Scratch(); var fake = new FakeRuntime();
        await using var session = new WorkflowSession(fake);
        await session.StartAsync().WaitAsync(TimeSpan.FromSeconds(5));
        var waits = new List<TimeSpan>();
        var runner = new CycleRunner(session, (wait, ct) => { waits.Add(wait); return Task.CompletedTask; });
        var result = await runner.RunAsync("SN001", TimeSpan.FromSeconds(10), temp.Path, CancellationToken.None);
        Assert.True(result.Forward.Passed); Assert.False(result.Reverse.Passed); Assert.False(result.Passed);
        Assert.NotEqual(result.Forward.ScopeId, result.Reverse.ScopeId);
        Assert.Equal(new ulong[] { 1, 2 }, fake.Sequences);
        Assert.Equal(TimeSpan.FromSeconds(10), Assert.Single(waits));
        Assert.DoesNotContain("stop", fake.Calls);
        await runner.RunAsync("SN002", TimeSpan.Zero, temp.Path, CancellationToken.None);
        Assert.Equal(4, fake.Triggers);
        await session.CloseAsync();
        Assert.Equal(1, fake.Calls.Count(x => x == "start")); Assert.Equal(1, fake.Calls.Count(x => x == "stop"));
        Assert.Equal(1, fake.Calls.Count(x => x == "release")); Assert.Equal(1, fake.Disposals);
        var calls = fake.Calls.ToArray(); Assert.True(Array.IndexOf(calls, "release") < Array.IndexOf(calls, "dispose"));
        Assert.Equal(4, calls.TakeWhile(x => x != "start").Count(x => x.StartsWith("subscribe:")));
    }
    [Theory] [InlineData(true, true, true)] [InlineData(false, true, false)] [InlineData(true, false, false)] [InlineData(false, false, false)]
    public void OverallJudgmentUsesBothDirections(bool forward, bool reverse, bool expected)
    {
        var a = new CaptureResult(MotorDirection.Forward, "r", "f", forward, "", "", "", 6, 2);
        var b = a with { Direction = MotorDirection.Reverse, ScopeId = "b", Passed = reverse };
        Assert.Equal(expected, new CycleResult(a, b).Passed);
    }
    [Theory] [InlineData("connect")] [InlineData("prepare")] [InlineData("ready")]
    public async Task StopDuringPreparationPreventsStart(string stage)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task Block(CancellationToken ct) { entered.TrySetResult(); await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
        var fake = new FakeRuntime();
        if (stage == "connect") fake.ConnectHook = Block;
        else if (stage == "prepare") fake.PrepareHook = Block;
        else fake.OmitReady = true;
        var session = new WorkflowSession(fake);
        var start = session.StartAsync();
        if (stage == "ready") await WaitUntil(() => fake.Calls.Count(x => x.StartsWith("subscribe:")) == 4);
        else await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try { await session.CloseAsync().WaitAsync(TimeSpan.FromSeconds(5)); } catch (AggregateException) { }
        await Assert.ThrowsAnyAsync<Exception>(() => start);
        Assert.DoesNotContain("start", fake.Calls); Assert.Equal(1, fake.Disposals);
    }
    [Fact] public async Task StartInFlightFinishesBeforeSingleStop()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fake = new FakeRuntime { StartHook = async () => { entered.TrySetResult(); await release.Task; } };
        var session = new WorkflowSession(fake);
        var start = session.StartAsync(); await entered.Task;
        var stop = session.CloseAsync(); var stopAgain = session.CloseAsync();
        Assert.Same(stop, stopAgain); Assert.DoesNotContain("stop", fake.Calls);
        release.SetResult(); await start; await stop.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, fake.Calls.Count(x => x == "stop"));
    }
    [Fact] public async Task LostStartReplyNeverRetriesAndClosesOwner()
    {
        var fake = new FakeRuntime { LoseStartReply = true }; var session = new WorkflowSession(fake);
        await Assert.ThrowsAnyAsync<Exception>(() => session.StartAsync());
        await Assert.ThrowsAnyAsync<Exception>(() => session.CloseAsync());
        Assert.Equal(1, fake.Calls.Count(x => x == "start")); Assert.DoesNotContain("stop", fake.Calls); Assert.Equal(1, fake.Disposals);
    }
    [Fact] public async Task LostTriggerReplyBlocksNextDirectionAndShutsDown()
    {
        using var temp = new Scratch(); var fake = new FakeRuntime { LoseTriggerReply = true }; var session = new WorkflowSession(fake);
        await session.StartAsync();
        await Assert.ThrowsAnyAsync<Exception>(() => new CycleRunner(session).RunAsync("SN", TimeSpan.Zero, temp.Path, CancellationToken.None));
        Assert.Equal(1, fake.Triggers); Assert.Equal(new ulong[] { 1 }, fake.Sequences); Assert.False(session.IsReady); Assert.Equal(1, fake.Disposals);
    }
    [Fact] public async Task CancellationWithMissingImageNeverProducesSuccessfulCapture()
    {
        using var temp = new Scratch(); var fake = new FakeRuntime { OmitImages = true }; var session = new WorkflowSession(fake);
        await session.StartAsync(); using var cancel = new CancellationTokenSource();
        var capture = session.CaptureAsync("SN", MotorDirection.Forward, temp.Path, cancel.Token);
        await WaitUntil(() => fake.Triggers == 1); cancel.Cancel();
        await Assert.ThrowsAnyAsync<Exception>(() => capture.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(session.IsReady); Assert.Equal(1, fake.Disposals);
        var manifest = File.ReadAllText(Directory.GetFiles(temp.Path, "capture.json", SearchOption.AllDirectories).Single());
        Assert.Contains("\"complete\": false", manifest);
    }
    [Fact] public async Task StreamFailureShutsDownWithoutWaitingCaptureTimeout()
    {
        using var temp = new Scratch(); var fake = new FakeRuntime { FailStream = true }; var session = new WorkflowSession(fake);
        await session.StartAsync();
        await Assert.ThrowsAnyAsync<Exception>(() => session.CaptureAsync("SN", MotorDirection.Forward, temp.Path, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(1, fake.Disposals);
    }
    [Fact] public async Task HardwareCleanupFailureIsReportedEvenAfterRunRelease()
    {
        var fake = new FakeRuntime { FailOnStop = true }; var session = new WorkflowSession(fake); await session.StartAsync();
        var error = await Assert.ThrowsAnyAsync<Exception>(() => session.CloseAsync());
        Assert.Contains("SDK Disconnect failed", error.ToString()); Assert.Contains("release", fake.Calls); Assert.Equal(1, fake.Disposals);
    }
    [Fact] public async Task CancelDuringIntervalPreventsReverseTrigger()
    {
        using var temp = new Scratch(); var fake = new FakeRuntime(); await using var session = new WorkflowSession(fake); await session.StartAsync();
        using var cancel = new CancellationTokenSource();
        var runner = new CycleRunner(session, (_, ct) => { cancel.Cancel(); return Task.FromCanceled(ct); });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runner.RunAsync("SN", TimeSpan.FromSeconds(10), temp.Path, cancel.Token));
        Assert.Equal(1, fake.Triggers);
    }
    [Fact] public async Task ParallelCaptureIsRejected()
    {
        using var temp = new Scratch(); var fake = new FakeRuntime { OmitImages = true }; var session = new WorkflowSession(fake); await session.StartAsync();
        using var cancel = new CancellationTokenSource(); var first = session.CaptureAsync("SN", MotorDirection.Forward, temp.Path, cancel.Token);
        await WaitUntil(() => fake.Triggers == 1);
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.CaptureAsync("other", MotorDirection.Reverse, temp.Path, CancellationToken.None));
        cancel.Cancel(); await Assert.ThrowsAnyAsync<Exception>(() => first);
    }
    private static async Task WaitUntil(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!condition()) await Task.Delay(10, timeout.Token);
    }
}
