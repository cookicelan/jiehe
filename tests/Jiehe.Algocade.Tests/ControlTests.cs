using Xunit;

namespace Jiehe.Algocade.Tests;

public sealed class ControlTests
{
    [Fact] public async Task UncertainTriggerRetriesSameSequenceThenAdvances()
    {
        await using var control = new WorkflowClientControl(); await control.StartAsync(() => Task.CompletedTask);
        var sequence = new List<ulong>(); var count = 0;
        Task<ulong> Fire(string id, ulong number)
        {
            sequence.Add(number); if (++count == 1) throw new TimeoutException("ack lost"); return Task.FromResult(number);
        }
        await Assert.ThrowsAsync<TimeoutException>(() => control.FireTriggerAsync("t", _ => true, Fire));
        await control.FireTriggerAsync("t", _ => true, Fire); await control.FireTriggerAsync("t", _ => true, Fire);
        Assert.Equal(new ulong[] { 1, 1, 2 }, sequence);
    }
    [Fact] public async Task StopRejectsNewTriggersAndWaitsAlreadyAcceptedCall()
    {
        await using var control = new WorkflowClientControl(); await control.StartAsync(() => Task.CompletedTask);
        var reply = new TaskCompletionSource<ulong>(TaskCreationOptions.RunContinuationsAsynchronously);
        var trigger = control.FireTriggerAsync("t", _ => true, (_, _) => reply.Task); var stopped = false;
        var stop = control.StopAsync(() => { stopped = true; return Task.CompletedTask; });
        Assert.False(stopped);
        await Assert.ThrowsAsync<InvalidOperationException>(() => control.FireTriggerAsync("t", _ => true, (_, seq) => Task.FromResult(seq)));
        var seal = control.SealAsync(); Assert.False(seal.IsCompleted);
        reply.SetResult(1); await trigger; await stop; await seal; Assert.True(stopped);
    }
    [Fact] public async Task NewControllerStartsSequenceAtOne()
    {
        for (int i = 0; i < 2; i++)
        {
            await using var control = new WorkflowClientControl(); await control.StartAsync(() => Task.CompletedTask);
            await control.FireTriggerAsync("t", _ => true, (_, number) => { Assert.Equal(1ul, number); return Task.FromResult(number); });
        }
    }
}
