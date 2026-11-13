using Algocade.Workflow.Protocol;
using Jiehe.Algocade.Core;
using Xunit;

namespace Jiehe.Algocade.Tests;

public sealed class ProtocolTests
{
    [Theory]
    [InlineData("http://localhost:1234")]
    [InlineData("https://127.0.0.1:1234")]
    [InlineData("http://127.0.0.1:1234/path")]
    [InlineData("http://user@127.0.0.1:1234")]
    [InlineData("http://127.0.0.1:1234/?token=secret")]
    [InlineData("http://127.0.0.1:1234/#fragment")]
    public void RejectUntrustedReadyAddress(string address) => Assert.Throws<InvalidDataException>(() => RuntimeProcess.ParseReady($"ALGOCADE_READY {address} {WorkflowContract.Hash}"));
    [Fact] public void AcceptExactLoopbackHandshake() => Assert.Equal(5678, RuntimeProcess.ParseReady($"ALGOCADE_READY http://127.0.0.1:5678 {WorkflowContract.Hash}").Port);
    [Fact] public void RejectContractMismatch() => Assert.Throws<InvalidDataException>(() => RuntimeProcess.ParseReady("ALGOCADE_READY http://127.0.0.1:5678 wrong"));
    [Fact] public void InvalidOverrideNeverFallsBack() => Assert.Throws<FileNotFoundException>(() => RuntimeProcess.ResolveExecutable("relative.exe"));
    [Fact] public void MissingCompletedIsFailure()
    {
        var validator = new StreamValidator("run-1", WorkflowContract.Signal);
        validator.Accept(new DataEvent { Ready = new SubscriptionReady() });
        validator.Accept(new DataEvent { Update = Frames.Frame(WorkflowContract.Signal) });
        Assert.Throws<InvalidDataException>(validator.End);
    }
    [Theory] [InlineData(0)] [InlineData(2)] public void RejectNoncontiguousSequences(long sequence)
    {
        var validator = new StreamValidator("run-1", WorkflowContract.Signal);
        validator.Accept(new DataEvent { Ready = new SubscriptionReady() });
        Assert.Throws<InvalidDataException>(() => validator.Accept(new DataEvent { Update = Frames.Frame(WorkflowContract.Signal, sequence: sequence) }));
    }
    [Fact] public void RejectLateSubscription()
    {
        var validator = new StreamValidator("run-1", WorkflowContract.Signal);
        Assert.Throws<InvalidDataException>(() => validator.Accept(new DataEvent { Ready = new SubscriptionReady { AfterSequence = 1 } }));
    }
    [Fact] public void CompletedThenEofIsValidButFurtherUpdatesFail()
    {
        var validator = new StreamValidator("run-1", WorkflowContract.Signal);
        validator.Accept(new DataEvent { Ready = new SubscriptionReady() });
        validator.Accept(new DataEvent { Completed = new RunStatus { RunId = "run-1", State = RunState.Stopped } });
        validator.End();
        Assert.Throws<InvalidDataException>(() => validator.Accept(new DataEvent { Update = Frames.Frame(WorkflowContract.Signal) }));
    }
    [Fact] public void CrossRunUpdateIsRejected()
    {
        var validator = new StreamValidator("another-run", WorkflowContract.Signal);
        validator.Accept(new DataEvent { Ready = new SubscriptionReady() });
        Assert.Throws<InvalidDataException>(() => validator.Accept(new DataEvent { Update = Frames.Frame(WorkflowContract.Signal) }));
    }
}
