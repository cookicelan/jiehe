using Jiehe.Algocade.Core.Motion;
using Xunit;

namespace Jiehe.Algocade.Tests;

public sealed class OutputJogTests
{
    [Theory][InlineData(1)][InlineData(2)][InlineData(3)][InlineData(4)][InlineData(5)][InlineData(6)]
    public async Task EachOutputTogglesItsActualStateWithoutMotorOrLimitFeedback(int number)
    {
        using var card=new SimulatedMotion();for(int n=1;n<=14;n++)card.SetInput(n,false);
        var jog=new OutputJog(card);await jog.ToggleAsync(number);Assert.Contains(number,jog.ActiveOutputs);Assert.True(card.ReadOutput(number));
        await jog.ToggleAsync(number);Assert.Empty(jog.ActiveOutputs);Assert.False(card.ReadOutput(number));
        Assert.Equal(new[]{(number,true),(number,false)},card.Writes.ToArray());
    }
    [Fact] public async Task ReleaseDuringSlowOnIsSerializedAfterIt()
    {
        using var card=new SimulatedMotion();using var allow=new ManualResetEventSlim();var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        card.AfterWrite=(n,on)=>{if(on){entered.TrySetResult();if(!allow.Wait(5000))throw new TimeoutException("test did not release native call");}};
        var jog=new OutputJog(card);Task begin=jog.ToggleAsync(3);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));Task end=jog.ReleaseAsync();Assert.False(end.IsCompleted);allow.Set();await Task.WhenAll(begin,end);
            Assert.False(card.ReadOutput(3));Assert.Equal(new[]{(3,true),(3,false)},card.Writes.ToArray());
        }
        finally {allow.Set();}
    }
    [Theory][InlineData(1)][InlineData(4)]
    public async Task MultipleOutputsStayOnAndStopClosesThemInReturnOrder(int first)
    {
        using var card=new SimulatedMotion();var jog=new OutputJog(card);
        await jog.ToggleAsync(first+2);await jog.ToggleAsync(first+1);await jog.ToggleAsync(first);
        Assert.Equal(new[]{first,first+1,first+2},jog.ActiveOutputs);Assert.All(jog.ActiveOutputs,n=>Assert.True(card.ReadOutput(n)));
        await jog.ReleaseAsync();await jog.ReleaseAsync();Assert.Empty(jog.ActiveOutputs);
        Assert.Equal(new[]{(first+2,true),(first+1,true),(first,true),(first,false),(first+1,false),(first+2,false)},card.Writes.ToArray());
    }
    [Fact] public async Task OnReplyFailureAttemptsOffEvenIfOnMightHaveReachedDevice()
    {
        using var card=new SimulatedMotion();card.AfterWrite=(n,on)=>{if(on)throw new IOException("ON reply lost");};var jog=new OutputJog(card);
        await Assert.ThrowsAsync<IOException>(()=>jog.ToggleAsync(4));Assert.False(card.ReadOutput(4));Assert.Empty(jog.ActiveOutputs);
        Assert.Equal(new[]{(4,true),(4,false)},card.Writes.ToArray());
    }
    [Fact] public async Task FailedOffRemainsTrackedAndCanBeRetried()
    {
        using var card=new SimulatedMotion();var jog=new OutputJog(card);await jog.ToggleAsync(1);
        card.AfterWrite=(n,on)=>{if(!on)throw new IOException("OFF reply lost");};
        await Assert.ThrowsAsync<IOException>(()=>jog.ReleaseAsync());Assert.Contains(1,jog.ActiveOutputs);
        await Assert.ThrowsAsync<InvalidOperationException>(()=>jog.ToggleAsync(6));card.AfterWrite=null;await jog.ReleaseAsync();Assert.Empty(jog.ActiveOutputs);
        Assert.Equal(new[]{(1,true),(1,false),(1,false)},card.Writes.ToArray());
    }
    [Fact] public async Task AlreadyOnReadbackMakesNextClickTurnItOff()
    {
        using var card=new SimulatedMotion();card.WriteOutput(6,true);var jog=new OutputJog(card);
        await jog.ToggleAsync(6);Assert.False(card.ReadOutput(6));Assert.Empty(jog.ActiveOutputs);
        Assert.Equal(new[]{(6,true),(6,false)},card.Writes.ToArray());
    }
    [Fact] public async Task ReadbackMismatchIsReportedAndOutputIsReleased()
    {
        using var card=new SimulatedMotion();card.AfterWrite=(n,on)=>{if(on)card.WriteOutput(n,false);};var jog=new OutputJog(card);
        var error=await Assert.ThrowsAsync<IOException>(()=>jog.ToggleAsync(2));Assert.Contains("回读不一致",error.Message);Assert.False(card.ReadOutput(2));Assert.Empty(jog.ActiveOutputs);
    }
    [Theory][InlineData(0)][InlineData(7)][InlineData(-1)]
    public async Task InvalidNumbersNeverReachHardware(int number)
    {
        using var card=new SimulatedMotion();var jog=new OutputJog(card);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(()=>jog.ToggleAsync(number));await Assert.ThrowsAsync<ArgumentOutOfRangeException>(()=>jog.TurnOffAsync(number));Assert.Empty(card.Writes);
    }
}
