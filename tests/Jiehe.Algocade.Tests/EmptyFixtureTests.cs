using Jiehe.Algocade.Core.Models;
using Jiehe.Algocade.Core.Motion;
using Xunit;

namespace Jiehe.Algocade.Tests;

public sealed class EmptyFixtureTests
{
    private static MotionSettings Settings=>new(){CylinderTimeoutSeconds=.15,FixtureSettleSeconds=0,SpinupSeconds=0};
    [Theory][InlineData(StationId.A)][InlineData(StationId.B)]
    public async Task EmptyVisitMovesAndHoldsInOrderWithoutPresenceOrChangingReplacementGate(StationId station)
    {
        using var card=new SimulatedMotion();var map=StationIoMap.For(station);card.SetInput(map.MotorPresent,false);
        var replacement=new MotorReplacementGate();replacement.Begin(station,false);
        await using var visit=new FixtureVisit(card,station,Settings,replacement,_=>{},emptyFixtureTest:true);
        Assert.True(visit.IsEmptyFixtureTest);await visit.EnterAsync(CancellationToken.None);await Task.Delay(100);
        Assert.False(visit.Failure.IsCompleted);Assert.All(map.Read(card).Outputs,value=>Assert.True(value));
        await visit.BeginReturnHome();Assert.True(replacement.NeedsRemoval(station));
        Assert.Equal(new[]{(map.SlideValve,true),(map.PressValve,true),(map.SensorValve,true),(map.SensorValve,false),(map.PressValve,false),(map.SlideValve,false)},card.Writes.ToArray());
    }
    [Fact] public async Task EmptyModeStillRejectsLimitConflictBeforeWriting()
    {
        using var card=new SimulatedMotion();card.SetInput(7,false);card.SetInput(6,true);
        await using var visit=new FixtureVisit(card,StationId.A,Settings,new(),_=>{},emptyFixtureTest:true);
        await Assert.ThrowsAsync<InvalidOperationException>(()=>visit.EnterAsync(CancellationToken.None));Assert.Empty(card.Writes);
    }
    [Fact] public async Task EmptyModeStillWaitsForEachLimitAndTimeoutDoesNotAdvanceToClamp()
    {
        using var card=new SimulatedMotion{FrozenOutput=3};card.SetInput(7,false);
        await using var visit=new FixtureVisit(card,StationId.A,Settings,new(),_=>{},emptyFixtureTest:true);
        await Assert.ThrowsAsync<TimeoutException>(()=>visit.EnterAsync(CancellationToken.None));Assert.Equal(new[]{(3,true)},card.Writes.ToArray());
        await visit.BeginReturnHome();Assert.All(card.ReadSnapshot().A.Outputs,value=>Assert.False(value));
    }
    [Fact] public async Task EmptyModeStillDetectsWorkingLimitLossAndHomes()
    {
        using var card=new SimulatedMotion();card.SetInput(14,false);
        await using var visit=new FixtureVisit(card,StationId.B,Settings,new(),_=>{},emptyFixtureTest:true);
        await visit.EnterAsync(CancellationToken.None);card.SetInput(13,false);
        await visit.Failure.WaitAsync(TimeSpan.FromSeconds(3));await visit.BeginReturnHome();Assert.Throws<IOException>(visit.ThrowIfFailed);
        Assert.All(card.ReadSnapshot().B.Outputs,value=>Assert.False(value));
    }
}
