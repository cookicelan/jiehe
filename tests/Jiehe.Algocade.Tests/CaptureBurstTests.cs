using System.Text.Json;
using Algocade.Workflow.Protocol;
using Jiehe.Algocade.Core;
using Jiehe.Algocade.Infrastructure.Algocade;
using Jiehe.Algocade.Infrastructure.Compatibility;
using Xunit;

namespace Jiehe.Algocade.Tests;

public sealed class CaptureBurstTests
{
    private sealed class SlowArchive(IClientCaptureArchive inner,ManualResetEventSlim entered,ManualResetEventSlim release):IClientCaptureArchive
    {
        public Task<CaptureResult> Completion=>inner.Completion;
        public void Accept(DataUpdate update){entered.Set();if(!release.Wait(TimeSpan.FromSeconds(10)))throw new TimeoutException("test writer was not released");inner.Accept(update);}
        public void Fail(Exception error)=>inner.Fail(error);
        public void Dispose()=>inner.Dispose();
    }
    private static DataUpdate Block(WorkflowProfile profile,int index,int count=1024,bool ends=false)
    {
        var frame=Frames.Frame(profile.Signal,sequence:index+1);frame.GenerationId="burst";
        frame.Mode=index==0?UpdateMode.Replace:UpdateMode.Append;frame.AppendKind=AppendKind.Samples;
        frame.Scope.Starts=index==0;frame.Scope.Ends=ends;frame.Signal.SampleRateHz=51200;
        frame.Signal.StartSampleIndex=(long)index*1024;frame.Signal.StartTimeSeconds=index*1024d/51200;
        frame.Signal.Samples.Clear();frame.Signal.Samples.Add(Enumerable.Range(index*1024,count).Select(i=>i/153600d));return frame;
    }
    [Fact] public async Task FullThreeSecondBurstIsLosslessWhileDiskIsBlockedAndContinuousReaderKeepsRunning()
    {
        using var temp=new Scratch();var profile=WorkflowProfile.Left;var fake=new FakeRuntime{Profile=profile,OmitSignal=true};
        using var entered=new ManualResetEventSlim();using var release=new ManualResetEventSlim();int received=0;
        var heard=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var session=new WorkflowSession(fake,frame=>
        {
            if(frame.EndpointId==profile.Signal)Interlocked.Increment(ref received);
            if(frame.EndpointId==profile.Continuous)heard.TrySetResult();
        },profile,(root,sn,direction,run,p)=>new SlowArchive(new CaptureArchive(root,sn,direction,run,p),entered,release));
        await session.StartAsync();Task<CaptureResult> capture=session.CaptureAsync("burst",MotorDirection.Forward,temp.Path,CancellationToken.None);
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(3)));
            for(int i=0;i<150;i++)fake.Publish(Block(profile,i,ends:i==149));
            fake.Publish(new(){RunId="run-1",EndpointId=profile.Continuous,Sequence=1,GenerationId="live",Signal=new(){SampleRateHz=51200}});
            await heard.Task.WaitAsync(TimeSpan.FromSeconds(3));await CoordinatorTests.Wait(()=>Volatile.Read(ref received)==150);
            Assert.False(capture.IsCompleted);Assert.InRange(session.PendingArchiveBytes,1_000_000,128*1024*1024);
        }
        finally{release.Set();}
        var result=await capture;Assert.Equal(153600,result.Samples);
        Assert.Equal(Enumerable.Range(0,153600).Select(i=>i/153600d),result.CalibratedSamples);
        using var manifest=JsonDocument.Parse(File.ReadAllBytes(Path.Combine(result.Directory,"capture.json")));Assert.True(manifest.RootElement.GetProperty("complete").GetBoolean());
        string? output=Environment.GetEnvironmentVariable("JIEHE_TEST_ARTIFACTS");
        if(!string.IsNullOrEmpty(output))File.Copy(result.DataFile,Path.Combine(output,"burst-51200-3s.tdms"),true);
    }
    [Fact] public async Task RealMemoryLimitStillFailsExplicitlyAndPreservesIncompleteManifest()
    {
        using var temp=new Scratch();var profile=WorkflowProfile.Right;var fake=new FakeRuntime{Profile=profile,OmitSignal=true};
        using var entered=new ManualResetEventSlim();using var release=new ManualResetEventSlim();
        var session=new WorkflowSession(fake,_=>{},profile,
            (root,sn,direction,run,p)=>new SlowArchive(new CaptureArchive(root,sn,direction,run,p),entered,release),archiveBufferBytes:16*1024);
        await session.StartAsync();Task<CaptureResult> capture=session.CaptureAsync("bounded",MotorDirection.Forward,temp.Path,CancellationToken.None);
        try{Assert.True(entered.Wait(TimeSpan.FromSeconds(3)));fake.Publish(Block(profile,0,4096));await Task.Delay(50);}
        finally{release.Set();}
        var error=await Assert.ThrowsAnyAsync<Exception>(()=>capture);Assert.Contains("缓存超过",error.ToString());
        try{await session.DisposeAsync();}catch{ }
        using var manifest=JsonDocument.Parse(File.ReadAllBytes(Directory.GetFiles(temp.Path,"capture.json",SearchOption.AllDirectories).Single()));
        Assert.False(manifest.RootElement.GetProperty("complete").GetBoolean());
    }
}
