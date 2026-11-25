using System.Text.Json;
using Algocade.Workflow.Protocol;
using Jiehe.Algocade.Core;
using Jiehe.Algocade.Core.Models;
using Jiehe.Algocade.Core.Services;
using Jiehe.Algocade.Infrastructure.Algocade;
using Jiehe.Algocade.Infrastructure.Audio;
using Jiehe.Algocade.Infrastructure.Compatibility;
using Jiehe.Algocade.Infrastructure.Persistence;
using Xunit;

namespace Jiehe.Algocade.Tests;

public sealed class BenchTests
{
    [Fact] public async Task ListeningCoversForwardAndChangeoverButStopsAtReverseWaveEndBeforeSlowAnalysis()
    {
        using var temp=new Scratch();var profile=WorkflowProfile.Left;var fake=new FakeRuntime{Profile=profile};var audio=new MemoryAudio();
        await using var client=new BenchClient(temp.Path,temp.Path,profile,transport:fake,audio:audio);await client.ConnectAsync(CancellationToken.None);client.Listen(true,.3);
        Assert.False(client.IsListening);Assert.False(client.ListeningWindowOpen);
        await client.CaptureAsync("正转",MotorDirection.Forward,CancellationToken.None);Assert.True(client.IsListening);Assert.True(client.ListeningWindowOpen);
        void Live(long sequence,long index)
        {
            var frame=new DataUpdate{RunId="run-1",EndpointId=profile.Continuous,Sequence=sequence,GenerationId="live",Mode=UpdateMode.Append,AppendKind=AppendKind.Samples,
                Signal=new SignalBatch{SampleRateHz=1000,StartSampleIndex=index,Measurement=new Measurement{Unit="g"}}};frame.Signal.Samples.Add(Enumerable.Repeat(.001,100));fake.Publish(frame);
        }
        Live(1,0);await CoordinatorTests.Wait(()=>audio.Heard.Count==1);
        fake.OmitImages=true;Task reverse=client.CaptureAsync("反转",MotorDirection.Reverse,CancellationToken.None);
        await CoordinatorTests.Wait(()=>!client.ListeningWindowOpen);Assert.False(reverse.IsCompleted);Assert.Null(audio.SelectedStation);
        client.Listen(true,.8,200);Live(2,100);await CoordinatorTests.Wait(()=>client.Diagnostics.Snapshot().Batches==2);
        Assert.Single(audio.Heard);Assert.False(client.IsListening);fake.Publish(Frames.Frame(profile.Overlay,"scope-2",2));await reverse;
    }
    [Fact] public async Task PreparationReceivesSensorDataWithoutShowingWaveformOrStartingAudio()
    {
        using var temp=new Scratch();var profile=WorkflowProfile.Left;var fake=new FakeRuntime{Profile=profile};var audio=new MemoryAudio();
        await using var client=new BenchClient(temp.Path,temp.Path,profile,transport:fake,audio:audio);
        await client.ConnectAsync(CancellationToken.None);client.Listen(true,.3);
        Assert.Null(audio.SelectedStation);
        var data=new DataUpdate{RunId="run-1",EndpointId=profile.Continuous,Sequence=1,GenerationId="preparation",Mode=UpdateMode.Append,AppendKind=AppendKind.Samples,
            Signal=new SignalBatch{SampleRateHz=1000,StartSampleIndex=0,Measurement=new Measurement{Unit="g"}}};
        data.Signal.Samples.Add(Enumerable.Repeat(.001,300));fake.Publish(data);
        await CoordinatorTests.Wait(()=>client.Diagnostics.Snapshot().Batches==1);
        Assert.Empty(client.Preview().Samples);Assert.Empty(audio.Heard);Assert.Equal(0,fake.Triggers);
    }
    [Theory][InlineData(StationId.A)][InlineData(StationId.B)]
    public async Task CapturePreviewUsesWholeSavedScopeAndResetsBetweenDirectionsWithoutInterruptingAudio(StationId station)
    {
        using var temp=new Scratch();var profile=WorkflowProfile.For(station);var fake=new FakeRuntime{Profile=profile,OmitSignal=true};var audio=new MemoryAudio();
        await using var client=new BenchClient(temp.Path,temp.Path,profile,transport:fake,audio:audio);await client.ConnectAsync(CancellationToken.None);client.Listen(true,.3);
        void Live(long sequence,long index,int count,double value)
        {
            var frame=new DataUpdate{RunId="run-1",EndpointId=profile.Continuous,Sequence=sequence,GenerationId="live",Mode=UpdateMode.Append,AppendKind=AppendKind.Samples,
                Scope=new Scope{Kind="run",Id="live",Starts=sequence==1},Signal=new SignalBatch{SampleRateHz=51200,StartSampleIndex=index,Measurement=new Measurement{Unit="g"}}};
            frame.Signal.Samples.Add(Enumerable.Repeat(value,count));fake.Publish(frame);
        }
        DataUpdate Recorded(long sequence,int count,double value,bool starts,bool ends,long index)
        {
            var frame=Frames.Frame(profile.Signal,"scope-1",sequence);frame.Mode=UpdateMode.Append;frame.AppendKind=AppendKind.Samples;
            frame.Scope.Starts=starts;frame.Scope.Ends=ends;frame.Signal.Samples.Clear();frame.Signal.Samples.Add(Enumerable.Repeat(value,count));
            frame.Signal.SampleRateHz=1000;frame.Signal.StartSampleIndex=index;frame.Signal.StartTimeSeconds=index/1000d;return frame;
        }
        Live(1,0,5120,.5);await CoordinatorTests.Wait(()=>client.Diagnostics.Snapshot().Batches==1);Assert.Empty(client.Preview().Samples);Assert.Empty(audio.Heard);
        var forward=client.CaptureAsync("整段正转",MotorDirection.Forward,CancellationToken.None);Assert.Empty(client.Preview().Samples);
        Live(2,5120,51200,.001);await CoordinatorTests.Wait(()=>client.Preview().DurationSeconds>=1);
        var first=Recorded(1,1000,.02,true,false,5000);fake.Publish(first);
        await CoordinatorTests.Wait(()=>client.Preview().Samples.FirstOrDefault()==.02);
        var second=Recorded(2,2000,.03,false,true,6000);fake.Publish(second);var saved=await forward;
        Assert.Equal(3000,saved.Samples);Assert.Equal(3,client.Preview().DurationSeconds);Assert.Contains(.02,client.Preview().Samples);Assert.Contains(.03,client.Preview().Samples);
        Live(3,56320,1024,.8);await CoordinatorTests.Wait(()=>client.Diagnostics.Snapshot().Batches==3);
        Assert.DoesNotContain(.8,client.Preview().Samples);Assert.DoesNotContain(.001,client.Preview().Samples);
        var reverse=client.CaptureAsync("整段反转",MotorDirection.Reverse,CancellationToken.None);Assert.Empty(client.Preview().Samples);
        var last=Frames.Frame(profile.Signal,"scope-2",3);last.Signal.Samples.Clear();last.Signal.Samples.Add([-.1,-.2,-.3,-.4,-.5,-.6]);fake.Publish(last);await reverse;
        Assert.Equal(new[]{-.1,-.2,-.3,-.4,-.5,-.6},client.Preview().Samples);Assert.Equal(3,client.Preview().DurationSeconds);
        Assert.Null(audio.SelectedStation);Assert.Equal(2,audio.Heard.Count);Assert.Equal(.8,audio.Heard[^1].Samples[0]);
        Assert.Equal(1000,first.Signal.Samples.Count);Assert.Equal(2000,second.Signal.Samples.Count);Assert.All(first.Signal.Samples,v=>Assert.Equal(.02,v));
    }
    [Fact] public async Task IdleClientHasNoDataPlaybackOrDiagnosticsUntilStartAndReportsPreparationFailure()
    {
        using var temp=new Scratch();var profile=WorkflowProfile.Left;var audio=new MemoryAudio();
        var fake=new FakeRuntime{Profile=profile,PrepareHook=_=>throw new IOException("模拟通道启动失败")};
        var client=new BenchClient(temp.Path,temp.Path,profile,transport:fake,audio:audio);
        await client.ConnectIdleAsync(CancellationToken.None);client.Listen(true,.3);
        Assert.True(client.IsConnected);Assert.False(client.IsReady);Assert.Null(audio.SelectedStation);Assert.Empty(audio.Heard);
        Assert.Empty(client.Preview().Samples);Assert.Equal("",client.DiagnosticDirectory);Assert.Equal(0,client.Diagnostics.Snapshot().Batches);
        Assert.Equal(new[]{"connect"},fake.Calls.ToArray());
        var error=await Assert.ThrowsAnyAsync<Exception>(()=>client.ConnectAsync(CancellationToken.None));
        Assert.Contains("模拟通道启动失败",error.ToString());Assert.False(client.IsReady);Assert.False(client.IsConnected);Assert.Equal(1,fake.Disposals);
        Assert.DoesNotContain("start",fake.Calls);Assert.DoesNotContain(fake.Calls,x=>x.StartsWith("subscribe:"));
        await Assert.ThrowsAnyAsync<Exception>(()=>client.DisposeAsync().AsTask());Assert.Equal(1,fake.Disposals);
    }
    [Fact] public async Task LifecycleMessagesSeparateSubscriptionSourceAudioCaptureAndShutdown()
    {
        using var temp=new Scratch();var profile=WorkflowProfile.Left;
        var fake=new FakeRuntime{Profile=profile};var audio=new MemoryAudio();var messages=new System.Collections.Concurrent.ConcurrentQueue<string>();
        await using var client=new BenchClient(temp.Path,temp.Path,profile,transport:fake,audio:audio);client.Message+=messages.Enqueue;
        await client.ConnectAsync(CancellationToken.None);client.Listen(true,.3);await client.CaptureAsync("时序检查",MotorDirection.Forward,CancellationToken.None);
        await client.DisposeAsync();var trace=messages.ToArray();
        int At(string text)=>Array.FindIndex(trace,line=>line.Contains(text,StringComparison.Ordinal));
        foreach(string expected in new[]{"5路事件监听已就绪","连续采集已启动","听音已启用","采集触发请求发送","波形分段结束已收到","本方向采集、分析及原始文件落盘完成","听音已关闭","请求结束连续采集","连续采集及事件监听已结束"})
            Assert.True(At(expected)>=0,expected);
        Assert.True(At("5路事件监听已就绪")<At("连续采集已启动"));
        Assert.True(At("听音已启用")<At("采集触发请求发送"));
        Assert.True(At("采集触发请求发送")<At("波形分段结束已收到"));
        Assert.True(At("波形分段结束已收到")<At("本方向采集、分析及原始文件落盘完成"));
        Assert.True(At("本方向采集、分析及原始文件落盘完成")<At("听音已关闭"));
        Assert.True(At("听音已关闭")<At("请求结束连续采集"));
        Assert.True(At("请求结束连续采集")<At("连续采集及事件监听已结束"));
    }
    [Theory] [InlineData(StationId.A)] [InlineData(StationId.B)]
    public void ProfilesExactlyMatchAuthorExportsAndSharedWireMessages(StationId station)
    {
        var p = WorkflowProfile.CurrentDetectionExport(station);
        string path = Path.Combine(AppContext.BaseDirectory, "AlgocadeProject", Path.ChangeExtension(p.Workflow, ".contract.json"));
        using var json = JsonDocument.Parse(File.ReadAllBytes(path));
        Assert.Equal(p.Hash, json.RootElement.GetProperty("contract_hash").GetString());
        var exported = json.RootElement.GetProperty("observations").EnumerateArray().Select(x => x.GetProperty("endpoint_id").GetString()).ToArray();
        Assert.All(p.ObservationIds, id => Assert.Contains(id, exported)); Assert.Equal(4, p.ObservationIds.Distinct().Count());
        var root = Path.GetDirectoryName(path)!;
        string Shared(string name) => System.Text.RegularExpressions.Regex.Replace(File.ReadAllText(Path.Combine(root, name)).Split("service WorkflowRuntime")[0], @"//[^\r\n]*|\s+", "");
        Assert.Equal(Shared("捷和电机_左工位.proto"), Shared(Path.ChangeExtension(p.Workflow, ".proto")));
        Assert.Equal("real", global::Algocade.Workflow.Protocol.SignalBatch.Descriptor.FindFieldByNumber(11).Name);
        Assert.Equal(station == StationId.A ? "d87a68ad-8fc8-407d-93ac-795aa5910878" : "cd409bd1-2c5e-4b0b-ba97-dc1bf7263e98", p.Continuous);
        Assert.Equal(p.Hash, RuntimeProcess.ParseReady("ALGOCADE_READY http://127.0.0.1:12345 " + p.Hash, p.Hash) is not null ? p.Hash : "");
        Assert.Throws<InvalidDataException>(() => RuntimeProcess.ParseReady("ALGOCADE_READY http://127.0.0.1:12345 " + p.Hash));
    }
    [Fact] public void SourceDelayAndIndexLossAreCountedIndependentlyFromSilentValues()
    {
        double now = 0; var d = new BenchDiagnostics(() => now);
        d.Continuous(0,1024,51200,"g",false); now=.02; d.Continuous(1024,1024,51200,"g",false);
        now=.25; d.Continuous(3072,1024,51200,"g",false);
        var s=d.Snapshot(); Assert.Equal(1,s.SourceLateIntervals); Assert.Equal(1024,s.MissingSourceSamples);
        Assert.InRange(s.MaxSourceGapMs,229,231); Assert.Equal(0,s.Underruns);
    }
    [Fact] public void NewGenerationAndReplaceResetIndexExpectationButNotCumulativeCounts()
    {
        double now=0;var d=new BenchDiagnostics(()=>now);
        d.Continuous(0,1024,51200,"a",false);now=.02;d.Continuous(0,1024,51200,"b",false);now=.04;d.Continuous(0,1024,51200,"b",true);
        Assert.Equal(0,d.Snapshot().MissingSourceSamples); Assert.Equal(3,d.Snapshot().Batches);
    }
    [Fact] public void StartupUnderrunsAreSeparateFromRunningUnderrunsAndMuting()
    {
        double now=0;var d=new BenchDiagnostics(()=>now);d.AudioStarted();d.AudioRead(1024,512);
        now=.3;d.AudioRead(1024,500);d.AudioStopped();d.AudioRead(1024,0);
        var s=d.Snapshot();Assert.Equal(512,s.StartupMissingAudioSamples);Assert.Equal(524,s.MissingAudioSamples);Assert.Equal(1,s.Underruns);
        Assert.Equal(2,s.AudioReads);Assert.InRange(s.ListeningSeconds,.299,.301);
    }
    [Fact] public void BufferCountsRealDeficitsAndOverflowWithoutInspectingSignalAmplitude()
    {
        double now=0;var d=new BenchDiagnostics(()=>now);var ring=new AudioRingBuffer(d);ring.Configure(1000);d.AudioStarted();
        ring.Append(new double[100]);now=.3;ring.Read(new float[80],0,80);Assert.Equal(0,d.Snapshot().Underruns);
        ring.Read(new float[80],0,80);Assert.Equal(60,d.Snapshot().MissingAudioSamples);
        ring.Append(new double[300]);Assert.Equal(100,d.Snapshot().DroppedAudioSamples);
    }
    [Fact] public void CallbackLatenessHasItsOwnCounter()
    {
        double now=0;var d=new BenchDiagnostics(()=>now);d.AudioStarted();d.AudioCallback(960);
        now=.02;d.AudioCallback(960);now=.3;d.AudioCallback(960);
        Assert.Equal(1,d.Snapshot().LateAudioCallbacks);Assert.InRange(d.Snapshot().MaxAudioCallbackGapMs,279,281);
    }
    [Fact] public void CaptureSeparatesWaveformTimeFromSlowImagesAndDiskCompletion()
    {
        double now=0;var d=new BenchDiagnostics(()=>now);d.BeginCapture();now=.02;d.CaptureSignal(1024,51200,"g",false,false);
        now=3;d.CaptureSignal(0,51200,"g",false,true);now=6;
        var t=d.FinishCapture("s","scope",153600,51200,true);
        Assert.Equal(3000,t.TriggerToWaveformMs,5);Assert.Equal(3000,t.WaveformWallMs!.Value,5);Assert.Equal(6000,t.CompleteAndFlushMs,5);Assert.False(t.ReceptionLate);
    }
    [Fact] public void DelayedSingleReplaceFrameIsStillFlaggedByTriggerToEndTiming()
    {
        double now=0;var d=new BenchDiagnostics(()=>now);d.BeginCapture();now=5;d.CaptureSignal(153600,51200,"g",true,true);
        var t=d.FinishCapture("s","scope",153600,51200,true);Assert.Equal(3000,t.WaveformWallMs!.Value,5);Assert.True(t.ReceptionLate);Assert.Equal(2000,t.TriggerExcessMs!.Value,5);
    }
    [Fact] public void FailedCaptureTimingContainsNoUnserializableNan()
    {
        var d=new BenchDiagnostics(()=>0);d.BeginCapture();var t=d.FinishCapture("x","",0,0,false,"missing");
        Assert.Null(t.WaveformWallMs);Assert.Null(t.TriggerExcessMs);Assert.Contains("missing",JsonSerializer.Serialize(t));
    }
    [Theory] [InlineData(StationId.A)] [InlineData(StationId.B)]
    public async Task TwoClientArchivesCompleteBeforeRunStopAndAudioRemainsIndependent(StationId station)
    {
        using var temp=new Scratch();var profile=WorkflowProfile.For(station);var fake=new FakeRuntime {Profile=profile};var audio=new MemoryAudio();
        await using var client=new BenchClient(temp.Path,temp.Path,profile,transport:fake,audio:audio);
        await client.ConnectAsync(CancellationToken.None);client.Listen(true,.3);
        var first=await client.CaptureAsync("no-qr-1",MotorDirection.Forward,CancellationToken.None);
        var second=await client.CaptureAsync("no-qr-2",MotorDirection.Reverse,CancellationToken.None);
        Assert.Equal(first.RunId,second.RunId);Assert.NotEqual(first.ScopeId,second.ScopeId);Assert.Null(audio.SelectedStation);
        Assert.True(File.Exists(first.DataFile));Assert.True(File.Exists(Path.Combine(second.Directory,"timing.json")));
        using var record=JsonDocument.Parse(File.ReadAllBytes(Path.Combine(second.Directory,"capture.json")));
        Assert.True(record.RootElement.GetProperty("complete").GetBoolean());Assert.Equal(profile.Hash,record.RootElement.GetProperty("contract_hash").GetString());
        Assert.DoesNotContain("stop",fake.Calls);Assert.Equal(2,fake.Triggers);
        client.Listen(false,.3);Assert.Null(audio.SelectedStation);
        await client.DisposeAsync();Assert.Equal(1,fake.Disposals);Assert.True(File.Exists(Path.Combine(client.DiagnosticDirectory,"summary.json")));
    }
    [Fact] public async Task CancellingBeforeTriggerKeepsRunAndListeningAliveWithoutFailedCapture()
    {
        using var temp = new Scratch(); var p = WorkflowProfile.Left; var fake = new FakeRuntime { Profile = p, TriggerNotReady = true }; var audio = new MemoryAudio();
        await using var client = new BenchClient(temp.Path, temp.Path, p, transport: fake, audio: audio);
        await client.ConnectAsync(CancellationToken.None); client.Listen(true, .3);
        using var cancellation = new CancellationTokenSource();
        var capture = client.CaptureAsync("cancel-before-send", MotorDirection.Forward, cancellation.Token);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => capture);
        Assert.Equal(0, fake.Triggers); Assert.True(client.IsReady); Assert.Null(audio.SelectedStation);
        Assert.Equal(0, client.Diagnostics.Snapshot().FailedCaptures); Assert.DoesNotContain("stop", fake.Calls);
    }
    [Fact] public async Task CancellingAfterTriggerFinishesAcceptedScopeAndKeepsListeningAlive()
    {
        using var temp = new Scratch(); var p = WorkflowProfile.Right; var fake = new FakeRuntime { Profile = p, OmitImages = true }; var audio = new MemoryAudio();
        await using var client = new BenchClient(temp.Path, temp.Path, p, transport: fake, audio: audio);
        await client.ConnectAsync(CancellationToken.None); client.Listen(true, .3);
        using var cancellation = new CancellationTokenSource();
        var capture = client.CaptureAsync("stop-after-send", MotorDirection.Reverse, cancellation.Token);
        Assert.Equal(1, fake.Triggers); cancellation.Cancel();
        Assert.False(capture.IsCompleted);
        fake.Publish(Frames.Frame(p.Overlay));
        var result = await capture.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(File.Exists(result.DataFile));
        Assert.Equal(1, client.Diagnostics.Snapshot().CompleteCaptures); Assert.True(client.IsReady);
        Assert.Null(audio.SelectedStation); Assert.DoesNotContain("stop", fake.Calls);
    }
    [Fact] public async Task EmptyScalarAndSignalEndFramesRetainLastValues()
    {
        using var temp=new Scratch();var p=WorkflowProfile.Right;
        using var archive=new CaptureArchive(temp.Path,"boundary",MotorDirection.Forward,"run-1",p);
        foreach(string endpoint in p.CaptureEndpoints)
        {
            var frame=Frames.Frame(endpoint);frame.Scope.Ends=false;archive.Accept(frame);
            var end=frame.Clone();end.Scope.Starts=false;end.Scope.Ends=true;end.Sequence++;
            if(endpoint==p.Signal) {end.Signal.Samples.Clear();end.Signal.SampleRateHz=0;}
            else if(endpoint==p.Prediction)end.Scalar=new Scalar();
            else end.ClearPayload();
            archive.Accept(end);
        }
        Assert.True((await archive.Completion).Passed);
    }
    [Fact] public void BenchSettingsAreSeparateAndRejectInvalidCustomerParameters()
    {
        using var temp=new Scratch();var store=new BenchSettingsStore(Path.Combine(temp.Path,"bench.json"));
        var value=new BenchSettings {StorageRoot=temp.Path,Station=1,RepeatCount=1000};store.Save(value);Assert.Equal(value,store.Load());
        Assert.Throws<ArgumentException>(()=>store.Save(value with {RepeatCount=0}));
        Assert.Throws<ArgumentException>(()=>store.Save(value with {LateThresholdMs=double.NaN}));
    }
    [Fact] public async Task BlockedArchiveDoesNotBlockContinuousListeningReader()
    {
        using var temp=new Scratch();var p=WorkflowProfile.Left;var fake=new FakeRuntime{Profile=p};
        using var entered=new ManualResetEventSlim();using var release=new ManualResetEventSlim();
        var heard=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var session=new WorkflowSession(fake, frame=>{if(frame.EndpointId==p.Continuous)heard.TrySetResult();},p,
            (root,sn,direction,run,profile)=>new TestArchive(new CaptureArchive(root,sn,direction,run,profile),()=>{entered.Set();release.Wait(TimeSpan.FromSeconds(5));}));
        await session.StartAsync();var capture=session.CaptureAsync("slow-disk",MotorDirection.Forward,temp.Path,CancellationToken.None);
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(2)));
            fake.Publish(new DataUpdate{RunId="run-1",EndpointId=p.Continuous,Sequence=1,GenerationId="live",Signal=new SignalBatch{SampleRateHz=51200}});
            await heard.Task.WaitAsync(TimeSpan.FromSeconds(1));Assert.False(capture.IsCompleted);
        }
        finally {release.Set();}
        Assert.True((await capture).Passed);
    }
    [Fact] public async Task DiskFailurePreservesIncompleteManifestAndShutsDownOwnedRun()
    {
        using var temp=new Scratch();var p=WorkflowProfile.Right;var fake=new FakeRuntime{Profile=p};
        var session=new WorkflowSession(fake,_=>{},p,
            (root,sn,direction,run,profile)=>new TestArchive(new CaptureArchive(root,sn,direction,run,profile),()=>throw new IOException("synthetic disk full")));
        await session.StartAsync();await Assert.ThrowsAnyAsync<Exception>(()=>session.CaptureAsync("disk-full",MotorDirection.Forward,temp.Path,CancellationToken.None));
        try{await session.CloseAsync();}catch(Exception){ }
        Assert.Equal(1,fake.Disposals);
        using var json=JsonDocument.Parse(File.ReadAllBytes(Directory.GetFiles(temp.Path,"capture.json",SearchOption.AllDirectories).Single()));
        Assert.False(json.RootElement.GetProperty("complete").GetBoolean());Assert.Contains("disk full",json.RootElement.GetProperty("reason").GetString());
    }
    private sealed class TestArchive(IClientCaptureArchive inner,Action beforeWrite):IClientCaptureArchive
    {
        public Task<CaptureResult> Completion=>inner.Completion;
        public void Accept(DataUpdate frame){beforeWrite();inner.Accept(frame);}
        public void Fail(Exception error)=>inner.Fail(error);
        public void Dispose()=>inner.Dispose();
    }
}
