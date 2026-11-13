using System.Collections.Concurrent;
using System.Diagnostics;
using Jiehe.Algocade.Core.Models;
using Jiehe.Algocade.Desktop.ViewModels;
using Jiehe.Algocade.Infrastructure.Algocade;
using Jiehe.Algocade.Infrastructure.Persistence;
using Xunit;

namespace Jiehe.Algocade.Tests;

public sealed class DirectionWaitSettingsTests
{
    [Fact] public void DefaultsAndRoundTripPreserveSeparateDirectionDelays()
    {
        using var temp=new Scratch();var store=new BenchSettingsStore(Path.Combine(temp.Path,"settings.json"));
        Assert.Equal(0,store.Load().ForwardWaitSeconds);Assert.Equal(2,store.Load().ReverseWaitSeconds);
        store.Save(new(){StorageRoot=temp.Path,ForwardWaitSeconds=.4,ReverseWaitSeconds=1.25});
        Assert.Equal(.4,store.Load().ForwardWaitSeconds);Assert.Equal(1.25,store.Load().ReverseWaitSeconds);
    }
    [Theory][InlineData(true,-.1)][InlineData(false,-.1)][InlineData(true,600.1)][InlineData(false,600.1)]
    [InlineData(true,double.NaN)][InlineData(false,double.NaN)][InlineData(true,double.PositiveInfinity)][InlineData(false,double.PositiveInfinity)]
    public void InvalidWaitsCannotEnterTheTest(bool forward,double seconds)
        =>Assert.Throws<ArgumentException>(()=>(forward?new BenchSettings{ForwardWaitSeconds=seconds}:new BenchSettings{ReverseWaitSeconds=seconds}).Validate());
}

[Collection("AvaloniaUI")]
public sealed class DirectionWaitUiTests
{
    private static string Settings(Scratch temp,double forward,double reverse)
    {
        string path=Path.Combine(temp.Path,"settings.json");new BenchSettingsStore(path).Save(new(){StorageRoot=temp.Path,AutoRounds=1,IntervalSeconds=0,
            ForwardWaitSeconds=forward,ReverseWaitSeconds=reverse,Motion=new(){Enabled=true,CylinderTimeoutSeconds=.5,FixtureSettleSeconds=0}});return path;
    }
    [Theory][InlineData(0,0)][InlineData(.25,.4)]
    public async Task EachStationUsesConfiguredDirectionDelaysAndPreservesListeningWindow(double forward,double reverse)
    {
        using var temp=new Scratch();var ui=UiSession.Shared;
        await ui.Dispatch(async()=>
        {
            using var card=new SimulatedMotion();var wall=Stopwatch.StartNew();var waiting=new Dictionary<StationId,double>();
            var forwardStarts=new ConcurrentDictionary<StationId,double>();var waveEnds=new ConcurrentDictionary<StationId,double>();var reverseStarts=new ConcurrentDictionary<StationId,double>();
            var audio=new Dictionary<StationId,MemoryAudio>();
            await using var model=new MainWindowViewModel(Settings(temp,forward,reverse),(p,s)=>
            {
                var heard=new MemoryAudio();audio[p.Station]=heard;
                var client=new BenchClient(temp.Path,s.StorageRoot,p,transport:new FakeRuntime{Profile=p,AutoContinuous=true},audio:heard);
                client.CaptureStarted+=direction=>{if(direction==Jiehe.Algocade.Core.MotorDirection.Forward)forwardStarts[p.Station]=wall.Elapsed.TotalSeconds;else reverseStarts[p.Station]=wall.Elapsed.TotalSeconds;};
                client.WaveformCompleted+=()=>{if(!reverseStarts.ContainsKey(p.Station))waveEnds[p.Station]=wall.Elapsed.TotalSeconds;};return client;
            },_=>card);
            model.PropertyChanged+=(_,e)=>
            {
                if(e.PropertyName==nameof(model.Status)&&model.Status.Contains("正转采集前等待"))
                {var station=model.Status.StartsWith("A")?StationId.A:StationId.B;waiting.TryAdd(station,wall.Elapsed.TotalSeconds);Assert.Null(audio[station].SelectedStation);}
            };
            await model.StartCollectionAsync();Assert.Equal(4,model.Completed);
            foreach(var station in new[]{StationId.A,StationId.B})
            {
                if(forward>0)Assert.True(forwardStarts[station]-waiting[station]>=forward-.02);
                Assert.True(reverseStarts[station]-waveEnds[station]>=reverse-.05);
                Assert.Null(audio[station].SelectedStation);
            }
            return true;
        },CancellationToken.None);
    }
    [Fact] public async Task StopDuringForwardDelayHomesWithoutFormalCaptureOrAudio()
    {
        using var temp=new Scratch();var ui=UiSession.Shared;
        await ui.Dispatch(async()=>
        {
            using var card=new SimulatedMotion();var fake=new FakeRuntime{Profile=WorkflowProfile.Left,AutoContinuous=true};var audio=new MemoryAudio();
            await using var model=new MainWindowViewModel(Settings(temp,30,2),(p,s)=>new BenchClient(temp.Path,s.StorageRoot,p,transport:fake,audio:audio),_=>card);
            Task run=model.StartCollectionAsync();await CoordinatorTests.Wait(()=>{model.Refresh();return model.A.RunStage==StationRunStage.ForwardWaiting;});
            Assert.Equal(0,fake.Triggers);Assert.Null(audio.SelectedStation);Assert.Empty(model.A.Waveform);
            model.StopCommand.Execute(null);await run;await model.StopCompletion;
            Assert.Equal(0,fake.Triggers);Assert.Equal(6,card.Writes.Count);Assert.False(card.ReadOutput(1));return true;
        },CancellationToken.None);
    }
    [Fact] public async Task LosingStabilityDuringForwardDelayRequiresNewStableDataBeforeCapture()
    {
        using var temp=new Scratch();var ui=UiSession.Shared;
        await ui.Dispatch(async()=>
        {
            using var card=new SimulatedMotion();var runtimes=new List<FakeRuntime>();
            await using var model=new MainWindowViewModel(Settings(temp,.7,0),(p,s)=>
            {var fake=new FakeRuntime{Profile=p,AutoContinuous=true};runtimes.Add(fake);return new BenchClient(temp.Path,s.StorageRoot,p,transport:fake,audio:new MemoryAudio());},_=>card);
            Task run=model.StartCollectionAsync();await CoordinatorTests.Wait(()=>{model.Refresh();return model.A.RunStage==StationRunStage.ForwardWaiting;});
            runtimes[0].AutoContinuousSlope=4;
            await CoordinatorTests.Wait(()=>{model.Refresh();return model.A.RunStage==StationRunStage.Stabilizing;});Assert.Equal(0,runtimes[0].Triggers);
            runtimes[0].AutoContinuousSlope=0;await run;Assert.Equal(4,model.Completed);return true;
        },CancellationToken.None);
    }
    [Fact] public async Task BothStationsWaitBeforeStabilityAndRequireFreshSamplesAfterTheWait()
    {
        using var temp=new Scratch();await UiSession.Shared.Dispatch(async()=>
        {
            string path=Settings(temp,1.2,0);var store=new BenchSettingsStore(path);store.Save(store.Load() with{StabilityTimeoutSeconds=.8});
            using var card=new SimulatedMotion();var wall=Stopwatch.StartNew();
            var runtimes=new Dictionary<StationId,FakeRuntime>();var waited=new Dictionary<StationId,double>();var checkedAt=new Dictionary<StationId,double>();
            var triggered=new Dictionary<StationId,double>();var audio=new Dictionary<StationId,MemoryAudio>();StationId current=StationId.A;
            await using var model=new MainWindowViewModel(path,(p,s)=>
            {
                current=p.Station;var fake=new FakeRuntime{Profile=p,AutoContinuous=true,AutoContinuousSlope=4};runtimes[p.Station]=fake;
                var heard=new MemoryAudio();audio[p.Station]=heard;
                var client=new BenchClient(temp.Path,s.StorageRoot,p,transport:fake,audio:heard);
                client.CaptureStarted+=direction=>{if(direction==Jiehe.Algocade.Core.MotorDirection.Forward)triggered[p.Station]=wall.Elapsed.TotalSeconds;};return client;
            },_=>card,new MemorySvm());
            model.PropertyChanged+=(_,e)=>
            {
                if(e.PropertyName!=nameof(model.Status))return;
                if(model.Status.Contains("正转采集前等待"))
                {waited.TryAdd(current,wall.Elapsed.TotalSeconds);runtimes[current].AutoContinuousSlope=0;Assert.Null(audio[current].SelectedStation);}
                if(model.Status.Contains("传感器判稳中"))
                {
                    Assert.True(waited.ContainsKey(current),"两个工位均应先执行正转前等待，再进入判稳。");
                    checkedAt.TryAdd(current,wall.Elapsed.TotalSeconds);Assert.True(wall.Elapsed.TotalSeconds-waited[current]>=1.18);
                    Assert.Equal(0,runtimes[current].Triggers);Assert.Null(audio[current].SelectedStation);
                }
            };
            await model.StartCollectionAsync();Assert.Equal(4,model.Completed);
            foreach(var station in new[]{StationId.A,StationId.B})
            {Assert.True(triggered[station]-checkedAt[station]>=.24,"等待前积累的稳定数据不能用于通过本次判稳。");}
            return true;
        },CancellationToken.None);
    }
}
