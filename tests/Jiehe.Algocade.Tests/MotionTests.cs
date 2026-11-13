using System.Collections.Concurrent;
using Jiehe.Algocade.Core.Models;
using Jiehe.Algocade.Core.Motion;
using Xunit;

namespace Jiehe.Algocade.Tests;

internal sealed class SimulatedMotion : IMotionController
{
    private readonly object gate=new();
    private readonly bool[] inputs=new bool[15],outputs=new bool[7];
    public readonly ConcurrentQueue<(int Output,bool Enabled)> Writes=new();
    public Action<int,bool>? AfterWrite;
    public int? FrozenOutput;
    public bool FailSnapshot;
    public bool ActiveHigh { get; }
    public int Disposals;
    public string IpAddress=>"192.168.0.11";
    public SimulatedMotion(bool activeHigh=true)
    {
        ActiveHigh=activeHigh;
        foreach(var map in new[]{StationIoMap.A,StationIoMap.B})
        {
            SetInput(map.SensorHome,true);SetInput(map.SensorWork,false);SetInput(map.PressHome,true);SetInput(map.PressWork,false);
            SetInput(map.SlideHome,true);SetInput(map.SlideWork,false);SetInput(map.MotorPresent,true);
        }
    }
    public void SetInput(int number,bool active){lock(gate)inputs[number]=ActiveHigh?active:!active;}
    public bool ReadInput(int number){lock(gate)return inputs[number];}
    public bool ReadOutput(int number){lock(gate)return outputs[number];}
    public void WriteOutput(int number,bool enabled)
    {
        lock(gate)
        {
            outputs[number]=enabled;Writes.Enqueue((number,enabled));
            var map=number<=3?StationIoMap.A:StationIoMap.B;
            int home=map.FirstInput+(number-map.FirstOutput)*2;
            if(number!=FrozenOutput){SetInput(home,!enabled);SetInput(home+1,enabled);}
            AfterWrite?.Invoke(number,enabled);
        }
    }
    public MotionIoSnapshot ReadSnapshot(){lock(gate){if(FailSnapshot)throw new IOException("fake IO read failure");return new(StationIoMap.A.Read(this),StationIoMap.B.Read(this),DateTimeOffset.UtcNow);}}
    public void Dispose()=>Interlocked.Increment(ref Disposals);
}

public sealed class MotionTests
{
    private static MotionSettings Settings(bool high=true)=>new(){Enabled=true,LimitsHigh=high,MotorPresentHigh=high,CylinderTimeoutSeconds=.15,FixtureSettleSeconds=0,SpinupSeconds=0};
    [Fact] public void ExistingATerminalsAndDuplicatedBTerminalsCoverExactlyTwentyPoints()
    {
        var a=StationIoMap.A;var b=StationIoMap.B;
        Assert.Equal(new[]{1,2,3,4,5,6,7},new[]{a.SensorHome,a.SensorWork,a.PressHome,a.PressWork,a.SlideHome,a.SlideWork,a.MotorPresent});
        Assert.Equal(new[]{8,9,10,11,12,13,14},new[]{b.SensorHome,b.SensorWork,b.PressHome,b.PressWork,b.SlideHome,b.SlideWork,b.MotorPresent});
        Assert.Equal(new[]{1,2,3,4,5,6},new[]{a.SensorValve,a.PressValve,a.SlideValve,b.SensorValve,b.PressValve,b.SlideValve});
    }
    [Theory][InlineData(StationId.A,true)][InlineData(StationId.B,true)][InlineData(StationId.A,false)][InlineData(StationId.B,false)]
    public async Task ForwardAndHomeFollowPhysicalOrderForSelectedStationOnly(StationId station,bool high)
    {
        using var card=new SimulatedMotion(high);var map=StationIoMap.For(station);var sequence=new FixtureMotionSequence(card,map,Settings(high));
        await sequence.MoveToWorkAsync(CancellationToken.None);sequence.Validate(map.Read(card),requireWork:true);
        await sequence.ReturnHomeAsync(CancellationToken.None);sequence.Validate(map.Read(card),requireHome:true);
        Assert.Equal(new[]{(map.SlideValve,true),(map.PressValve,true),(map.SensorValve,true),(map.SensorValve,false),(map.PressValve,false),(map.SlideValve,false)},card.Writes.ToArray());
    }
    [Theory][InlineData("missing")][InlineData("conflict")][InlineData("output")]
    public async Task InvalidInitialConditionCannotEnergizeAnyValve(string fault)
    {
        using var card=new SimulatedMotion();
        if(fault=="missing")card.SetInput(7,false);
        if(fault=="conflict")card.SetInput(2,true);
        if(fault=="output"){card.WriteOutput(1,true);while(card.Writes.TryDequeue(out _)){};}
        var sequence=new FixtureMotionSequence(card,StationIoMap.A,Settings());
        await Assert.ThrowsAsync<InvalidOperationException>(()=>sequence.MoveToWorkAsync(CancellationToken.None));Assert.Empty(card.Writes);
    }
    [Fact] public async Task SlideTimeoutDoesNotClampOrExtendProbe()
    {
        using var card=new SimulatedMotion{FrozenOutput=3};var sequence=new FixtureMotionSequence(card,StationIoMap.A,Settings());
        await Assert.ThrowsAsync<TimeoutException>(()=>sequence.MoveToWorkAsync(CancellationToken.None));Assert.Equal(new[]{(3,true)},card.Writes.ToArray());
        await sequence.ReturnHomeAsync(CancellationToken.None);Assert.All(card.ReadSnapshot().A.Outputs,v=>Assert.False(v));
    }
    [Fact] public async Task LossOfSlideWorkPositionDuringClampPreventsProbeExtension()
    {
        using var card=new SimulatedMotion();card.AfterWrite=(number,on)=>{if(number==2&&on)card.SetInput(6,false);};
        var sequence=new FixtureMotionSequence(card,StationIoMap.A,Settings());
        await Assert.ThrowsAsync<InvalidOperationException>(()=>sequence.MoveToWorkAsync(CancellationToken.None));Assert.DoesNotContain((1,true),card.Writes);
        await sequence.ReturnHomeAsync(CancellationToken.None);
    }
    [Fact] public async Task ProbeHomeTimeoutPreventsUnclampAndSlideMovement()
    {
        using var card=new SimulatedMotion();var sequence=new FixtureMotionSequence(card,StationIoMap.A,Settings());
        await sequence.MoveToWorkAsync(CancellationToken.None);card.FrozenOutput=1;
        await Assert.ThrowsAsync<TimeoutException>(()=>sequence.ReturnHomeAsync(CancellationToken.None));
        Assert.Equal(new[]{(3,true),(2,true),(1,true),(1,false)},card.Writes.ToArray());
    }
    [Fact] public async Task WorkFeedbackCannotHideAnUnexpectedlyDisabledValve()
    {
        using var card=new SimulatedMotion();var sequence=new FixtureMotionSequence(card,StationIoMap.A,Settings());
        await sequence.MoveToWorkAsync(CancellationToken.None);card.FrozenOutput=3;card.WriteOutput(3,false);
        Assert.Throws<InvalidOperationException>(()=>sequence.Validate(StationIoMap.A.Read(card),requireWork:true));
        card.FrozenOutput=null;await sequence.ReturnHomeAsync(CancellationToken.None);
    }
    [Fact] public async Task ProbeLosingHomeDuringUnclampPreventsSlideRetraction()
    {
        using var card=new SimulatedMotion();var sequence=new FixtureMotionSequence(card,StationIoMap.A,Settings());
        await sequence.MoveToWorkAsync(CancellationToken.None);card.AfterWrite=(number,on)=>{if(number==2&&!on)card.SetInput(1,false);};
        await Assert.ThrowsAsync<InvalidOperationException>(()=>sequence.ReturnHomeAsync(CancellationToken.None));Assert.DoesNotContain((3,false),card.Writes);
    }
    [Fact] public void RemovalRequiresContinuousThreeHundredMillisecondsAndRepeatIsExplicit()
    {
        var gate=new MotorReplacementGate();var now=DateTimeOffset.UtcNow;gate.Begin(StationId.A,false);
        gate.Observe(StationId.A,false,now);gate.Observe(StationId.A,false,now.AddMilliseconds(299));Assert.True(gate.NeedsRemoval(StationId.A));
        gate.Observe(StationId.A,true,now.AddMilliseconds(300));gate.Observe(StationId.A,false,now.AddMilliseconds(400));
        gate.Observe(StationId.A,false,now.AddMilliseconds(699));Assert.Throws<InvalidOperationException>(()=>gate.Begin(StationId.A,false));
        gate.Observe(StationId.A,false,now.AddMilliseconds(700));gate.Begin(StationId.A,false);Assert.True(gate.NeedsRemoval(StationId.A));
        gate.Begin(StationId.A,true);Assert.False(gate.NeedsRemoval(StationId.B));
    }
    [Fact] public async Task StopWhileWaitingForProductNeverWritesOutputEvenWithRepeatEnabled()
    {
        using var card=new SimulatedMotion();card.SetInput(7,false);using var stop=new CancellationTokenSource(150);
        await using var visit=new FixtureVisit(card,StationId.A,Settings() with{RepeatSameMotor=true},new(),_=>{});
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>visit.EnterAsync(stop.Token));await visit.BeginReturnHome();Assert.Empty(card.Writes);
    }
    [Fact] public async Task MotorLossHomesIndependentlyOfPendingAnalysisAndReportsFailure()
    {
        using var card=new SimulatedMotion();await using var visit=new FixtureVisit(card,StationId.B,Settings(),new(),_=>{});
        await visit.EnterAsync(CancellationToken.None);var pendingAnalysis=new TaskCompletionSource();card.SetInput(14,false);
        await visit.Failure.WaitAsync(TimeSpan.FromSeconds(3));await visit.BeginReturnHome();
        Assert.False(pendingAnalysis.Task.IsCompleted);Assert.NotNull(visit.HomeConfirmedMs);Assert.Throws<IOException>(visit.ThrowIfFailed);
        Assert.Equal(new[]{(6,true),(5,true),(4,true),(4,false),(5,false),(6,false)},card.Writes.ToArray());
    }
    [Fact] public async Task CancellationAfterWorkStartsHomingWithoutWaitingForCaller()
    {
        using var card=new SimulatedMotion();using var stop=new CancellationTokenSource();
        await using var visit=new FixtureVisit(card,StationId.A,Settings(),new(),_=>{});await visit.EnterAsync(stop.Token);stop.Cancel();
        await CoordinatorTests.Wait(()=>visit.HomeConfirmedMs is not null);Assert.Equal(6,card.Writes.Count);
        await Task.WhenAll(visit.BeginReturnHome(),visit.BeginReturnHome());Assert.Equal(6,card.Writes.Count);
    }
    [Fact] public async Task UncertainOutputErrorStillAttemptsOrderedCleanup()
    {
        using var card=new SimulatedMotion();card.AfterWrite=(number,on)=>{if(number==3&&on)throw new IOException("reply lost after output");};
        await using var visit=new FixtureVisit(card,StationId.A,Settings(),new(),_=>{});
        await Assert.ThrowsAsync<IOException>(()=>visit.EnterAsync(CancellationToken.None));await visit.BeginReturnHome();
        Assert.Equal(new[]{(3,true),(1,false),(2,false),(3,false)},card.Writes.ToArray());
    }
    [Theory][InlineData("not-ip",5,0,0)][InlineData("192.168.0.11",0,0,0)][InlineData("192.168.0.11",5,-1,0)][InlineData("192.168.0.11",5,0,double.NaN)]
    public void InvalidSettingsAreRejected(string ip,double timeout,double settle,double spinup)
        =>Assert.Throws<ArgumentException>(()=>new MotionSettings{IpAddress=ip,CylinderTimeoutSeconds=timeout,FixtureSettleSeconds=settle,SpinupSeconds=spinup}.Validate());
}
