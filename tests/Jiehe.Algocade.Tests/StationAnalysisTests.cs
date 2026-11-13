using Jiehe.Algocade.Core;
using Jiehe.Algocade.Core.Models;
using Jiehe.Algocade.Infrastructure.Svm;
using Xunit;
using Algocade.Workflow.Protocol;

namespace Jiehe.Algocade.Tests;

public sealed class StationAnalysisTests
{
    [Theory]
    [InlineData(true,true,true,"OK")][InlineData(false,true,true,"NG")]
    [InlineData(true,false,true,"NG")][InlineData(true,true,false,"NG")][InlineData(false,false,false,"NG")]
    public void VerdictRequiresAllThreePassAndAnyNgWins(bool forward, bool reverse, bool svm, string expected)
        => Assert.Equal(expected, InspectionDecision.Combine(forward, reverse, new(svm)));
    [Fact] public void MissingOrFailedAnalysisNeverBecomesOk()
    {
        Assert.Equal("分析中",InspectionDecision.Combine(true,true,null));
        Assert.Equal("分析中",InspectionDecision.Combine(null,true,new(true)));
        Assert.Equal("未判定",InspectionDecision.Combine(true,true,new(null,Error:"模型缺失")));
        Assert.Equal("NG",InspectionDecision.Combine(false,true,new(null,Error:"模型缺失")));
    }
    internal static StationAnalysisRequest Request(Scratch temp, string id="one", StationId station=StationId.A)
    {
        CaptureResult Capture(MotorDirection direction,double value)
        {
            string path=Path.Combine(temp.Path,id,direction.ToString());Directory.CreateDirectory(path);
            return new(direction,"same-run",id+direction,true,"","",path,3000,1000)
                { CalibratedSamples=Enumerable.Repeat(value,3000).ToArray(),Unit="g" };
        }
        return new(id,station,Capture(MotorDirection.Forward,.01),Capture(MotorDirection.Reverse,.02));
    }
    [Fact] public async Task QueueReturnsImmediatelyAndKeepsStationAndPairIdentity()
    {
        using var temp=new Scratch();var blocked=new TaskCompletionSource<SvmResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var svm=new MemorySvm{Hook=ct=>blocked.Task.WaitAsync(ct)};
        await using var queue=new StationAnalysisQueue(svm);
        var result=new TaskCompletionSource<StationAnalysisResult>(TaskCreationOptions.RunContinuationsAsynchronously);queue.Completed+=x=>result.TrySetResult(x);
        var request=Request(temp,station:StationId.B);Assert.True(queue.TryEnqueue(request));
        await CoordinatorTests.Wait(()=>svm.Calls==1);Assert.False(result.Task.IsCompleted);
        blocked.SetResult(new(false,1.23456789,"高置信NG"));
        var completed=await result.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Same(request,completed.Request);Assert.Equal(StationId.B,completed.Request.Station);Assert.Equal("NG",completed.Verdict);
        Assert.True(File.Exists(Path.Combine(request.Reverse.Directory,"inspection.json")));
    }
    [Theory][InlineData("run")][InlineData("rate")][InlineData("length")][InlineData("unit")][InlineData("nan")]
    public async Task InvalidPairsAreReportedWithoutCallingModel(string invalid)
    {
        using var temp=new Scratch();var request=Request(temp);var svm=new MemorySvm();
        request=invalid switch {
            "run"=>request with{Reverse=request.Reverse with{RunId="other"}},
            "rate"=>request with{Reverse=request.Reverse with{SampleRate=2000}},
            "length"=>request with{Reverse=request.Reverse with{CalibratedSamples=[1]}},
            "unit"=>request with{Reverse=request.Reverse with{Unit="V"}},
            _=>request with{Reverse=request.Reverse with{CalibratedSamples=Enumerable.Repeat(double.NaN,3000).ToArray()}}
        };
        await using var queue=new StationAnalysisQueue(svm);var done=new TaskCompletionSource<StationAnalysisResult>(TaskCreationOptions.RunContinuationsAsynchronously);queue.Completed+=x=>done.TrySetResult(x);
        Assert.True(queue.TryEnqueue(request));var value=await done.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotNull(value.Svm.Error);Assert.Equal("未判定",value.Verdict);Assert.Equal(0,svm.Calls);
    }
    [Fact] public async Task FullQueueRejectsWithoutBlockingAndShutdownCancelsInference()
    {
        using var temp=new Scratch();var svm=new MemorySvm{Hook=async ct=>{await Task.Delay(Timeout.Infinite,ct);return new(true);}};
        var cancelled=new System.Collections.Concurrent.ConcurrentQueue<StationAnalysisResult>();
        var queue=new StationAnalysisQueue(svm,capacity:1);queue.Completed+=x=>cancelled.Enqueue(x);Assert.True(queue.TryEnqueue(Request(temp,"first")));
        await CoordinatorTests.Wait(()=>svm.Calls==1);Assert.True(queue.TryEnqueue(Request(temp,"second")));
        Assert.False(queue.TryEnqueue(Request(temp,"third")));await queue.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2,cancelled.Count);Assert.All(cancelled,x=>{Assert.True(x.Cancelled);Assert.Equal("未判定",x.Verdict);Assert.True(File.Exists(Path.Combine(x.Request.Reverse.Directory,"inspection.json")));});
    }
    [Fact] public async Task TimeoutIsAnIncompleteResultAndDoesNotPretendNg()
    {
        using var temp=new Scratch();var svm=new MemorySvm{Hook=async ct=>{await Task.Delay(Timeout.Infinite,ct);return new(true);}};
        await using var queue=new StationAnalysisQueue(svm,timeout:TimeSpan.FromMilliseconds(40));
        var done=new TaskCompletionSource<StationAnalysisResult>(TaskCreationOptions.RunContinuationsAsynchronously);queue.Completed+=x=>done.TrySetResult(x);
        Assert.True(queue.TryEnqueue(Request(temp)));var value=await done.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("未判定",value.Verdict);Assert.NotNull(value.Svm.Error);
    }
    [Fact] public async Task SvmWaveformUsesOnlyFinalGenerationAndHonorsReplaceThenAppend()
    {
        using var temp=new Scratch();using var archive=new CaptureArchive(temp.Path,"synthetic",MotorDirection.Forward,"run-1",WorkflowProfile.Left);
        DataUpdate Signal(string generation,UpdateMode mode,long start,int count,double value,bool first,bool last,long sequence)
        {
            var frame=Frames.Frame(WorkflowContract.Signal,sequence:sequence);frame.GenerationId=generation;frame.Mode=mode;frame.AppendKind=AppendKind.Samples;
            frame.Scope.Starts=first;frame.Scope.Ends=last;frame.Signal.SampleRateHz=1000;frame.Signal.StartSampleIndex=start;frame.Signal.Samples.Clear();frame.Signal.Samples.Add(Enumerable.Repeat(value,count));return frame;
        }
        archive.Accept(Signal("old",UpdateMode.Replace,0,1000,.111,true,false,1));
        archive.Accept(Signal("new",UpdateMode.Replace,0,1000,.002,false,false,2));
        archive.Accept(Signal("new",UpdateMode.Append,1000,1000,.003,false,false,3));
        archive.Accept(Signal("new",UpdateMode.Append,2000,1000,.004,false,true,4));
        archive.Accept(Frames.Frame(WorkflowContract.Original));archive.Accept(Frames.Frame(WorkflowContract.Overlay));archive.Accept(Frames.Frame(WorkflowContract.Passed));
        var result=await archive.Completion;Assert.Equal(3000,result.CalibratedSamples.Length);Assert.Equal("g",result.Unit);
        Assert.Equal(.002,result.CalibratedSamples[0]);Assert.Equal(.003,result.CalibratedSamples[1000]);Assert.Equal(.004,result.CalibratedSamples[2000]);Assert.DoesNotContain(.111,result.CalibratedSamples);
    }
}
