using Algocade.Workflow.Protocol;
using Avalonia.Controls;
using Avalonia.Headless;
using Jiehe.Algocade.Core.Models;
using Jiehe.Algocade.Desktop;
using Jiehe.Algocade.Desktop.ViewModels;
using Jiehe.Algocade.Infrastructure.Algocade;
using Jiehe.Algocade.Infrastructure.Persistence;
using Xunit;

namespace Jiehe.Algocade.Tests;

[Collection("AvaloniaUI")]
public sealed class StartupUiTests
{
    private static string Settings(Scratch temp,bool motion=true,int station=0)
    {
        string path=Path.Combine(temp.Path,"settings.json");
        new BenchSettingsStore(path).Save(new BenchSettings{StorageRoot=temp.Path,Station=station,IntervalSeconds=0,AutoRounds=1,
            Motion=new(){Enabled=motion,CylinderTimeoutSeconds=.3,FixtureSettleSeconds=0,SpinupSeconds=0,RepeatSameMotor=true}});
        return path;
    }

    private static DataUpdate Continuous(WorkflowProfile profile,long sequence,long index,double level)
    {
        var frame=new DataUpdate{RunId="run-1",EndpointId=profile.Continuous,Sequence=sequence,GenerationId="live",Mode=UpdateMode.Append,AppendKind=AppendKind.Samples,
            Scope=new Scope{Id="continuous",Kind="run",Starts=sequence==1},Signal=new SignalBatch{SampleRateHz=51200,StartSampleIndex=index,Measurement=new Measurement{Unit="g"}}};
        frame.Signal.Samples.Add(Enumerable.Repeat(level,1024));return frame;
    }

    [Fact] public async Task StartupConnectsInterfacesOnceWithoutSubscriptionsCaptureAudioOrOutputs()
    {
        var ui=UiSession.Shared;using var temp=new Scratch();
        await ui.Dispatch(async()=>
        {
            using var card=new SimulatedMotion();var fake=new FakeRuntime();var audio=new MemoryAudio();int clients=0,motion=0;
            await using var model=new MainWindowViewModel(Settings(temp,station:1),(p,s)=>
            {clients++;fake.Profile=p;return new BenchClient(temp.Path,s.StorageRoot,p,transport:fake,audio:audio);},_=>
            {Assert.Null(audio.SelectedStation);motion++;return card;});
            Assert.Equal(0,clients);Assert.Equal(0,motion);
            Task first=model.InitializeAsync();Assert.Same(first,model.InitializeAsync());await first;await model.InitializeAsync();model.Refresh();
            Assert.Equal(1,clients);Assert.Equal(1,motion);Assert.Equal(WorkflowProfile.Left,fake.Profile);
            Assert.Equal(0,model.SelectedStation);Assert.Null(audio.SelectedStation);Assert.Empty(audio.Heard);
            Assert.True(model.MotionConnected);Assert.False(model.AllowRealOutputs);Assert.Empty(card.Writes);Assert.Equal(0,fake.Triggers);
            Assert.Equal(new[]{"connect"},fake.Calls.ToArray());Assert.Empty(model.A.Waveform);Assert.False(model.CanListen);
            Assert.Contains("已连接",model.Connection);Assert.Contains("未启动",model.CardStatus);Assert.Contains("静音",model.Listening);
            model.Volume=55;model.ListeningGain=250;model.ListeningEnabled=false;model.ListeningEnabled=true;
            model.SettingsCommand.Execute(null);model.HomeCommand.Execute(null);await model.ConnectDevicesAsync();model.Refresh();
            Assert.Equal(new[]{"connect"},fake.Calls.ToArray());Assert.Null(audio.SelectedStation);Assert.Empty(model.A.Waveform);
            Assert.True(model.StartCollectionCommand.CanExecute(null));Assert.True(model.StopCommand.CanExecute(null));return true;
        },CancellationToken.None);
    }

    [Fact] public async Task WindowOpenedStartsConnectionsWithoutStartingCycle()
    {
        var ui=UiSession.Shared;using var temp=new Scratch();
        await ui.Dispatch(async()=>
        {
            using var card=new SimulatedMotion();var fake=new FakeRuntime();await using var model=new MainWindowViewModel(Settings(temp),(p,s)=>
            {fake.Profile=p;return new BenchClient(temp.Path,s.StorageRoot,p,transport:fake,audio:new MemoryAudio());},_=>card);
            var window=new MainWindow(model,autoConnect:true);window.Show();await model.Initialization;
            Assert.True(model.MotionConnected);Assert.Equal(0,fake.Triggers);Assert.Empty(card.Writes);
            Assert.Equal(new[]{"connect"},fake.Calls.ToArray());
            Assert.True(window.FindControl<Button>("StartCollectionButton")!.IsEnabled);
            await model.DisposeAsync();window.Close();return true;
        },CancellationToken.None);
    }

    [Theory][InlineData(true,true)][InlineData(false,true)][InlineData(true,false)][InlineData(false,false)]
    public async Task FailureOfOneCardDoesNotPreventOtherCardConnectionButAlwaysPreventsFullCycle(bool acquisitionFails,bool motionWasEnabled)
    {
        var ui=UiSession.Shared;using var temp=new Scratch();
        await ui.Dispatch(async()=>
        {
            using var card=new SimulatedMotion();var fake=new FakeRuntime{ConnectHook=acquisitionFails?_=>throw new IOException("模拟采集失败"):null};var audio=new MemoryAudio();
            await using var model=new MainWindowViewModel(Settings(temp,motion:motionWasEnabled),(p,s)=>
            {fake.Profile=p;return new BenchClient(temp.Path,s.StorageRoot,p,transport:fake,audio:audio);},_=>!acquisitionFails?throw new IOException("模拟运动卡失败"):card);
            await model.InitializeAsync();model.Refresh();
            Assert.Equal(acquisitionFails,model.MotionConnected);Assert.Null(audio.SelectedStation);
            Assert.Contains(acquisitionFails?"模拟采集失败":"模拟运动卡失败",model.Status);
            await Assert.ThrowsAsync<IOException>(()=>model.StartCollectionAsync());Assert.Empty(card.Writes);Assert.Equal(0,fake.Triggers);return true;
        },CancellationToken.None);
    }

    [Fact] public async Task StopDuringPreparationCancelsConnectionsAndDoesNotResumeAfterwards()
    {
        var ui=UiSession.Shared;using var temp=new Scratch();
        await ui.Dispatch(async()=>
        {
            var fake=new FakeRuntime{ConnectHook=ct=>Task.Delay(Timeout.Infinite,ct)};int motions=0;var audio=new MemoryAudio();
            await using var model=new MainWindowViewModel(Settings(temp),(p,s)=>
            {fake.Profile=p;return new BenchClient(temp.Path,s.StorageRoot,p,transport:fake,audio:audio);},_=>{motions++;return new SimulatedMotion();});
            Task startup=model.InitializeAsync();await CoordinatorTests.Wait(()=>fake.Calls.Contains("connect"));
            model.StopCommand.Execute(null);await startup.WaitAsync(TimeSpan.FromSeconds(10));await model.StopCompletion.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(0,motions);Assert.Null(audio.SelectedStation);Assert.Equal(0,fake.Triggers);Assert.Equal(1,fake.Disposals);
            Assert.True(model.StartCollectionCommand.CanExecute(null));Assert.Contains("已停止",model.Status);return true;
        },CancellationToken.None);
    }

    [Fact] public async Task CloseDuringMotionConnectionDisposesLateConnectionWithoutOutputs()
    {
        var ui=UiSession.Shared;using var temp=new Scratch();
        await ui.Dispatch(async()=>
        {
            using var card=new SimulatedMotion();var allow=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var model=new MainWindowViewModel(Settings(temp),(p,s)=>new BenchClient(temp.Path,s.StorageRoot,p,transport:new FakeRuntime{Profile=p},audio:new MemoryAudio()),_=>
            {entered.SetResult();allow.Task.GetAwaiter().GetResult();return card;});
            Task startup=model.InitializeAsync();await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));Task close=model.DisposeAsync().AsTask();allow.TrySetResult();
            await startup;await close.WaitAsync(TimeSpan.FromSeconds(10));Assert.Equal(1,card.Disposals);Assert.Empty(card.Writes);Assert.False(model.MotionConnected);return true;
        },CancellationToken.None);
    }

    [Theory][InlineData(true,1)][InlineData(false,2)]
    public async Task StartAlwaysRunsMotionAndAnalysisAndReusesStartupLeftConnection(bool motionWasEnabled,int rounds)
    {
        var ui=UiSession.Shared;using var temp=new Scratch();
        await ui.Dispatch(async()=>
        {
            using var card=new SimulatedMotion();var runtimes=new List<FakeRuntime>();var audio=new List<MemoryAudio>();
            await using var model=new MainWindowViewModel(Settings(temp,motion:motionWasEnabled),(p,s)=>
            {
                if(runtimes.Count>0)Assert.Equal(1,runtimes[^1].Disposals);
                var fake=new FakeRuntime{Profile=p,AutoContinuous=true};var heard=new MemoryAudio();runtimes.Add(fake);audio.Add(heard);
                return new BenchClient(temp.Path,s.StorageRoot,p,transport:fake,audio:heard);
            },_=>card);
            await model.InitializeAsync();Assert.Empty(card.Writes);Assert.False(model.AllowRealOutputs);
            Assert.Equal(new[]{"connect"},runtimes[0].Calls.ToArray());Assert.Null(audio[0].SelectedStation);
            model.AutoRounds=rounds;
            await model.StartCollectionAsync();Assert.Equal(4*rounds,model.Completed);Assert.True(model.AllowRealOutputs);Assert.True(model.MotionEnabled);
            Assert.True(new BenchSettingsStore(Path.Combine(temp.Path,"settings.json")).Load().Motion.Enabled);
            Assert.Equal(Enumerable.Range(0,rounds*2).Select(i=>i%2==0?StationId.A:StationId.B),runtimes.Select(r=>r.Profile!.Station));
            Assert.All(runtimes,r=>
            {
                Assert.Equal(1,r.Calls.Count(x=>x=="connect"));Assert.Equal(2,r.Triggers);Assert.Equal(1,r.Disposals);
                var calls=r.Calls.ToArray();int started=Array.IndexOf(calls,"start");
                Assert.All(r.ObservationIds,id=>Assert.InRange(Array.IndexOf(calls,"subscribe:"+id),0,started-1));
            });Assert.All(audio,a=>Assert.Null(a.SelectedStation));
            var expectedPair=new[]{(3,true),(2,true),(1,true),(1,false),(2,false),(3,false),(6,true),(5,true),(4,true),(4,false),(5,false),(6,false)};
            Assert.Equal(Enumerable.Range(0,rounds).SelectMany(_=>expectedPair),card.Writes.ToArray());
            Assert.NotNull(model.A.Forward.Image);Assert.NotNull(model.A.Reverse.Image);Assert.NotNull(model.B.Forward.Image);Assert.NotNull(model.B.Reverse.Image);
            Assert.Equal(4*rounds,Directory.GetFiles(temp.Path,"capture.json",SearchOption.AllDirectories).Length);return true;
        },CancellationToken.None);
    }

    [Fact] public async Task StopWhileIdleClosesAcquisitionAndStartReconnectsFromLeft()
    {
        var ui=UiSession.Shared;using var temp=new Scratch();
        await ui.Dispatch(async()=>
        {
            using var card=new SimulatedMotion();var runtimes=new List<FakeRuntime>();var audio=new List<MemoryAudio>();
            await using var model=new MainWindowViewModel(Settings(temp,motion:false),(p,s)=>
            {var fake=new FakeRuntime{Profile=p,AutoContinuous=true};var heard=new MemoryAudio();runtimes.Add(fake);audio.Add(heard);return new BenchClient(temp.Path,s.StorageRoot,p,transport:fake,audio:heard);},_=>card);
            await model.InitializeAsync();model.StopCommand.Execute(null);Assert.Null(audio[0].SelectedStation);await model.StopCompletion;
            Assert.Equal(1,runtimes[0].Disposals);Assert.True(model.MotionConnected);Assert.Empty(card.Writes);
            await model.StartCollectionAsync();Assert.Equal(4,model.Completed);Assert.Equal(new[]{StationId.A,StationId.A,StationId.B},runtimes.Select(r=>r.Profile!.Station));
            Assert.Equal(0,runtimes[0].Triggers);Assert.All(runtimes,r=>Assert.Equal(1,r.Disposals));return true;
        },CancellationToken.None);
    }

    [Fact] public async Task StopImmediatelyMutesAndFreezesButDrainsAcceptedCaptureWithoutNextTrigger()
    {
        var ui=UiSession.Shared;using var temp=new Scratch();
        await ui.Dispatch(async()=>
        {
            using var card=new SimulatedMotion();var fake=new FakeRuntime{OmitImages=true,OmitSignal=true,AutoContinuous=true};var audio=new MemoryAudio();int creates=0;BenchClient? active=null;
            await using var model=new MainWindowViewModel(Settings(temp,motion:false),(p,s)=>
            {creates++;fake.Profile=p;return active=new BenchClient(temp.Path,s.StorageRoot,p,transport:fake,audio:audio);},_=>card);
            await model.InitializeAsync();Assert.Equal(new[]{"connect"},fake.Calls.ToArray());
            Task run=model.StartCollectionAsync();await CoordinatorTests.Wait(()=>fake.Triggers==1);
            await CoordinatorTests.Wait(()=>audio.Heard.Count>0&&active!.Preview().DurationSeconds>0);
            model.Refresh();var frozen=model.A.Waveform;
            model.StopCommand.Execute(null);Assert.Null(audio.SelectedStation);Assert.False(model.CanListen);Assert.False(model.StopCompletion.IsCompleted);
            int heardBefore=audio.Heard.Count;long batchesBefore=active!.Diagnostics.Snapshot().Batches;
            model.Volume=60;model.ListeningGain=200;model.ListeningEnabled=false;model.ListeningEnabled=true;Assert.Null(audio.SelectedStation);
            fake.AutoContinuousValue=.5;await CoordinatorTests.Wait(()=>active!.Diagnostics.Snapshot().Batches>batchesBefore);
            model.Refresh();Assert.Same(frozen,model.A.Waveform);Assert.Equal(heardBefore,audio.Heard.Count);Assert.Equal(0,fake.Disposals);
            fake.Publish(Frames.Frame(fake.Profile!.Signal,"scope-1",1));fake.Publish(Frames.Frame(fake.Profile!.Overlay,"scope-1",1));
            await run.WaitAsync(TimeSpan.FromSeconds(10));await model.StopCompletion.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(1,creates);Assert.Equal(1,fake.Triggers);Assert.Equal(1,fake.Disposals);Assert.Equal(1,model.Completed);Assert.NotNull(model.A.Forward.Image);Assert.Null(model.A.Reverse.Image);
            Assert.True(File.Exists(Directory.GetFiles(temp.Path,"*.tdms",SearchOption.AllDirectories).Single()));
            Assert.Equal(new[]{(3,true),(2,true),(1,true),(1,false),(2,false),(3,false)},card.Writes.ToArray());return true;
        },CancellationToken.None);
    }

    [Fact] public async Task SavedCaptureOnlyFlagCannotBypassOtherStationHomeCheck()
    {
        var ui=UiSession.Shared;using var temp=new Scratch();
        await ui.Dispatch(async()=>
        {
            using var card=new SimulatedMotion();card.SetInput(12,false);var runtimes=new List<FakeRuntime>();
            await using var model=new MainWindowViewModel(Settings(temp,motion:false),(p,s)=>
            {var fake=new FakeRuntime{Profile=p};runtimes.Add(fake);return new BenchClient(temp.Path,s.StorageRoot,p,transport:fake,audio:new MemoryAudio());},_=>card);
            await model.InitializeAsync();
            await Assert.ThrowsAsync<InvalidOperationException>(()=>model.StartCollectionAsync());
            Assert.Empty(card.Writes);Assert.All(runtimes,r=>Assert.Equal(0,r.Triggers));Assert.Equal(0,model.Completed);return true;
        },CancellationToken.None);
    }
}
