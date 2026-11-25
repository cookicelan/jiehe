using Avalonia.Controls;
using Avalonia.Headless;
using Algocade.Workflow.Protocol;
using Jiehe.Algocade.Core.Models;
using Jiehe.Algocade.Core.Services;
using Jiehe.Algocade.Desktop;
using Jiehe.Algocade.Desktop.ViewModels;
using Jiehe.Algocade.Desktop.Views;
using Jiehe.Algocade.Infrastructure.Algocade;
using Jiehe.Algocade.Infrastructure.Persistence;
using Xunit;

namespace Jiehe.Algocade.Tests;

public sealed class StabilityGateTests
{
    private static SignalFrame Frame(StationId station,long index,int count,double value,string generation="live",bool replace=false)
        =>new(station,"run","",generation,index,1000,Enumerable.Repeat(value,count).ToArray(),replace,false,false,"g");
    [Fact] public async Task ResetRequiresNewContiguousPointThreeSecondsAndCannotReuseEarlierStableData()
    {
        await using var monitor=new StabilityMonitor();monitor.Push(Frame(StationId.A,0,300,.001));
        await CoordinatorTests.Wait(()=>monitor.IsStable(StationId.A));monitor.Reset(StationId.A);Assert.False(monitor.IsStable(StationId.A));
        monitor.Push(Frame(StationId.A,300,200,.001));monitor.Push(Frame(StationId.B,0,300,.001));
        await CoordinatorTests.Wait(()=>monitor.IsStable(StationId.B));Assert.False(monitor.IsStable(StationId.A));
        monitor.Push(Frame(StationId.A,500,100,.001));await CoordinatorTests.Wait(()=>monitor.IsStable(StationId.A));
    }
    [Theory][InlineData("gap")][InlineData("generation")][InlineData("replace")]
    public async Task BrokenSignalCannotCombineOldPartialWindowWithNewData(string change)
    {
        await using var monitor=new StabilityMonitor();monitor.Reset(StationId.A);monitor.Push(Frame(StationId.A,0,200,.001));
        long index=change=="gap"?500:200;string generation=change=="generation"?"new":"live";
        monitor.Push(Frame(StationId.A,index,100,.001,generation,change=="replace"));monitor.Push(Frame(StationId.B,0,300,.001));
        await CoordinatorTests.Wait(()=>monitor.IsStable(StationId.B));Assert.False(monitor.IsStable(StationId.A));
        monitor.Push(Frame(StationId.A,index+100,200,.001,generation));await CoordinatorTests.Wait(()=>monitor.IsStable(StationId.A));
    }
    [Fact] public async Task StableReadingExpiresWhenNewDataStops()
    {
        double now=0;await using var monitor=new StabilityMonitor(()=>now);monitor.Push(Frame(StationId.A,0,300,.001));
        await CoordinatorTests.Wait(()=>monitor.IsStable(StationId.A));now=.6;Assert.False(monitor.IsStable(StationId.A));Assert.Equal("等待新数据",monitor.GetStatus(StationId.A));
        monitor.Push(Frame(StationId.A,300,300,.001));await CoordinatorTests.Wait(()=>monitor.IsStable(StationId.A));
    }
    [Theory][InlineData(0)][InlineData(.29)][InlineData(120.1)][InlineData(double.NaN)]
    public void InvalidStabilityTimeoutCannotDisableGate(double timeout)
        =>Assert.Throws<ArgumentException>(()=>new BenchSettings{StabilityTimeoutSeconds=timeout}.Validate());
    [Fact] public void StabilityTimeoutDefaultsAndRoundTrips()
    {
        using var temp=new Scratch();var path=Path.Combine(temp.Path,"settings.json");File.WriteAllText(path,"{}");var store=new BenchSettingsStore(path);
        Assert.Equal(10,store.Load().StabilityTimeoutSeconds);store.Save(new(){StorageRoot=temp.Path,StabilityTimeoutSeconds=12.5});Assert.Equal(12.5,store.Load().StabilityTimeoutSeconds);
    }
}

[Collection("AvaloniaUI")]
public sealed class StabilityGateUiTests
{
    private static string Settings(Scratch temp,double timeout=3)
    {
        string path=Path.Combine(temp.Path,"settings.json");new BenchSettingsStore(path).Save(new(){StorageRoot=temp.Path,AutoRounds=1,IntervalSeconds=0,StabilityTimeoutSeconds=timeout,
            Motion=new(){Enabled=true,CylinderTimeoutSeconds=.3,FixtureSettleSeconds=0,SpinupSeconds=0,RepeatSameMotor=true}});return path;
    }
    private static void Save(Window window,string name)
    {
        string? output=Environment.GetEnvironmentVariable("JIEHE_TEST_ARTIFACTS");if(string.IsNullOrEmpty(output))return;
        using var frame=window.CaptureRenderedFrame();Assert.NotNull(frame);frame.Save(Path.Combine(output,name));
    }
    [Fact] public async Task UnstableSensorBlocksFormalCaptureAndShowsStagesThenAudioStartsOnlyWithSavedWindow()
    {
        var ui=UiSession.Shared;using var temp=new Scratch();
        await ui.Dispatch(async()=>
        {
            using var card=new SimulatedMotion();var runtimes=new List<FakeRuntime>();var audios=new List<MemoryAudio>();
            await using var model=new MainWindowViewModel(Settings(temp,10),(p,s)=>
            {
                var fake=new FakeRuntime{Profile=p,AutoContinuous=true,AutoContinuousValue=p.Station==StationId.A?.5:.001,AutoContinuousSlope=p.Station==StationId.A?4:0,OmitSignal=p.Station==StationId.A};
                var audio=new MemoryAudio();runtimes.Add(fake);audios.Add(audio);return new BenchClient(temp.Path,s.StorageRoot,p,transport:fake,audio:audio);
            },_=>card);
            var window=new MainWindow(model){Width=1280,Height=800};window.Show();await model.InitializeAsync();model.Refresh();Assert.Equal("待开始",model.A.Result);
            Task run=model.StartCollectionAsync();await CoordinatorTests.Wait(()=>{model.Refresh();return model.A.RunStage==StationRunStage.Stabilizing;});
            Assert.Equal(0,runtimes[0].Triggers);Assert.Null(audios[0].SelectedStation);Assert.Empty(model.A.Waveform);Assert.False(model.CanListen);
            Assert.True(card.ReadOutput(1));Assert.Equal("传感器判稳中",window.FindControl<StationPanel>("StationA")!.FindControl<TextBlock>("StationRunState")!.Text);
            Save(window,"stage-stabilizing-1280.png");runtimes[0].AutoContinuousValue=.001;runtimes[0].AutoContinuousSlope=0;
            await CoordinatorTests.Wait(()=>{model.Refresh();return runtimes[0].Triggers==1&&audios[0].Heard.Count>0&&model.A.Waveform.Length>0;});
            Assert.Equal(StationRunStage.ForwardCapturing,model.A.RunStage);Assert.True(model.CanListen);Assert.Equal(StationId.A,audios[0].SelectedStation);Assert.NotEmpty(model.A.Waveform);
            Save(window,"stage-forward-listening-1280.png");runtimes[0].OmitSignal=false;runtimes[0].Publish(Frames.Frame(runtimes[0].Profile!.Signal));
            await CoordinatorTests.Wait(()=>{model.Refresh();return model.A.RunStage==StationRunStage.Changeover;});
            Assert.Equal(StationId.A,audios[0].SelectedStation);Assert.Equal("等待反转中",model.A.Result);Save(window,"stage-changeover-1280.png");
            await run;model.Refresh();Assert.Equal(4,model.Completed);Assert.Equal("NG",model.A.Result);Assert.Equal("NG",model.B.Result);Assert.All(audios,a=>Assert.Null(a.SelectedStation));
            await model.DisposeAsync();window.Close();return true;
        },CancellationToken.None);
    }
    [Theory][InlineData("timeout")][InlineData("stop")][InlineData("lost-work")]
    public async Task FailedOrStoppedStabilityWaitHomesStationAndNeverTriggersOrStartsB(string action)
    {
        var ui=UiSession.Shared;using var temp=new Scratch();
        await ui.Dispatch(async()=>
        {
            using var card=new SimulatedMotion();var runtimes=new List<FakeRuntime>();var audio=new MemoryAudio();
            await using var model=new MainWindowViewModel(Settings(temp,action=="timeout"?.6:3),(p,s)=>
            {var fake=new FakeRuntime{Profile=p,AutoContinuous=true,AutoContinuousValue=.5,AutoContinuousSlope=4};runtimes.Add(fake);return new BenchClient(temp.Path,s.StorageRoot,p,transport:fake,audio:audio);},_=>card);
            Task run=model.StartCollectionAsync();await CoordinatorTests.Wait(()=>{model.Refresh();return model.A.RunStage==StationRunStage.Stabilizing;});
            Assert.Empty(model.A.Waveform);Assert.Null(audio.SelectedStation);Assert.Equal(0,runtimes[0].Triggers);
            if(action=="stop"){model.StopCommand.Execute(null);await run;await model.StopCompletion;}
            else {if(action=="lost-work")card.SetInput(2,false);await Assert.ThrowsAsync<IOException>(()=>run);}
            model.Refresh();Assert.Single(runtimes);Assert.Equal(0,runtimes[0].Triggers);Assert.Null(audio.SelectedStation);Assert.Equal(0,model.Completed);
            Assert.Equal("未判定",model.A.Result);Assert.Equal(action=="stop"?"已停止":"异常",model.A.StageText);
            Assert.Equal(new[]{(3,true),(2,true),(1,true),(1,false),(2,false),(3,false)},card.Writes.ToArray());
            Assert.Empty(Directory.GetFiles(temp.Path,"capture.json",SearchOption.AllDirectories));return true;
        },CancellationToken.None);
    }
}
