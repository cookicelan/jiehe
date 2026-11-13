using System.Text.Json;
using Avalonia;
using Avalonia.Headless;
using Jiehe.Algocade.Core.Models;
using Jiehe.Algocade.Core.Motion;
using Jiehe.Algocade.Desktop;
using Jiehe.Algocade.Desktop.ViewModels;
using Jiehe.Algocade.Infrastructure.Algocade;
using Jiehe.Algocade.Infrastructure.Persistence;
using Xunit;

namespace Jiehe.Algocade.Tests;

[Collection("AvaloniaUI")]
public sealed class MotionUiTests
{
    private static string Settings(Scratch temp,bool enabled=true)
    {
        string path=Path.Combine(temp.Path,"settings.json");new BenchSettingsStore(path).Save(new BenchSettings
        {StorageRoot=temp.Path,IntervalSeconds=0,Motion=new(){Enabled=enabled,CylinderTimeoutSeconds=.15,FixtureSettleSeconds=0,SpinupSeconds=0,RepeatSameMotor=true}});return path;
    }
    [Fact] public async Task ConnectionOnlyReadsIoAndManualStopReturnsOnlySelectedStation()
    {
        var ui=UiSession.Shared;using var temp=new Scratch();
        await ui.Dispatch(async()=>
        {
            using var card=new SimulatedMotion();int creates=0;await using var model=new MainWindowViewModel(Settings(temp),motionFactory:_=>{creates++;return card;});
            Assert.Equal(0,creates);Assert.False(model.AllowRealOutputs);await model.ConnectMotionAsync();model.Refresh();
            Assert.Empty(card.Writes);Assert.Equal(7,model.MotionA.Inputs.Count);Assert.Equal(3,model.MotionB.Outputs.Count);
            Assert.False(model.EnterFixtureCommand.CanExecute(null));await model.EnterFixtureAsync();Assert.Empty(card.Writes);
            model.SelectedStation=1;model.AllowRealOutputs=true;await model.EnterFixtureAsync();
            Assert.False(model.AlternatingCommand.CanExecute(null));model.MotionEnabled=false;Assert.False(model.AlternatingCommand.CanExecute(null));
            model.StopCommand.Execute(null);await CoordinatorTests.Wait(()=>card.Writes.Count==6);await model.DisconnectMotionAsync();
            Assert.Equal(new[]{(6,true),(5,true),(4,true),(4,false),(5,false),(6,false)},card.Writes.ToArray());Assert.Equal(1,card.Disposals);
            return true;
        },CancellationToken.None);
    }
    [Fact] public async Task FullAlternatingPairMovesBothStationsAndPersistsMotionTimes()
    {
        var ui=UiSession.Shared;using var temp=new Scratch();
        await ui.Dispatch(async()=>
        {
            using var card=new SimulatedMotion();var profiles=new List<StationId>();
            await using var model=new MainWindowViewModel(Settings(temp),(p,s)=>
            {
                if(p.Station==StationId.B)Assert.All(card.ReadSnapshot().A.Outputs,x=>Assert.False(x));
                profiles.Add(p.Station);return new BenchClient(temp.Path,s.StorageRoot,p,transport:new FakeRuntime{Profile=p,AutoContinuous=true},audio:new MemoryAudio());
            },_=>card);
            await model.ConnectMotionAsync();model.AllowRealOutputs=true;model.AutoRounds=1;await model.RunAlternatingAsync();
            Assert.Equal(new[]{StationId.A,StationId.B},profiles);Assert.Equal(4,model.Completed);
            Assert.Equal(new[]{(3,true),(2,true),(1,true),(1,false),(2,false),(3,false),(6,true),(5,true),(4,true),(4,false),(5,false),(6,false)},card.Writes.ToArray());
            foreach(string line in File.ReadAllLines(Path.Combine(model.AutomaticDirectory,"stations.jsonl")))
            {
                using var json=JsonDocument.Parse(line);var value=json.RootElement;Assert.True(value.GetProperty("MotionEnabled").GetBoolean());
                Assert.True(value.GetProperty("Complete").GetBoolean());Assert.True(value.GetProperty("HomeConfirmedMs").GetDouble()>=value.GetProperty("WorkConfirmedMs").GetDouble());
            }
            return true;
        },CancellationToken.None);
    }
    [Theory][InlineData(false)][InlineData(true)]
    public async Task ReverseWaveformHomesBeforeDelayedInferenceAndFailedHomeNeverStartsB(bool failHome)
    {
        var ui=UiSession.Shared;using var temp=new Scratch();
        await ui.Dispatch(async()=>
        {
            using var card=new SimulatedMotion();var runtimes=new List<FakeRuntime>();
            await using var model=new MainWindowViewModel(Settings(temp),(p,s)=>
            {var fake=new FakeRuntime{Profile=p,AutoContinuous=true};runtimes.Add(fake);return new BenchClient(temp.Path,s.StorageRoot,p,transport:fake,audio:new MemoryAudio());},_=>card);
            await model.ConnectMotionAsync();model.AllowRealOutputs=true;model.AutoRounds=1;Task run=model.RunAlternatingAsync();
            await CoordinatorTests.Wait(()=>model.A.Forward.Image is not null);runtimes[0].OmitImages=true;if(failHome)card.FrozenOutput=1;
            await CoordinatorTests.Wait(()=>card.Writes.Contains((1,false)));
            Assert.False(run.IsCompleted);Assert.Null(model.A.Reverse.Image);
            if(failHome)
            {
                await Assert.ThrowsAsync<IOException>(()=>run);Assert.Single(runtimes);Assert.DoesNotContain((2,false),card.Writes);Assert.DoesNotContain((6,true),card.Writes);
                using var station=JsonDocument.Parse(File.ReadAllLines(Path.Combine(model.AutomaticDirectory,"stations.jsonl")).Single());Assert.False(station.RootElement.GetProperty("Complete").GetBoolean());
                card.FrozenOutput=null; // Restore simulated feedback so final independent shutdown can also verify home.
            }
            else
            {
                await CoordinatorTests.Wait(()=>card.Writes.Contains((3,false)));Assert.False(run.IsCompleted);Assert.Single(runtimes);
                Assert.All(card.ReadSnapshot().A.Outputs,on=>Assert.False(on));
                runtimes[0].Publish(Frames.Frame(runtimes[0].Profile!.Overlay,"scope-2",2));await run;
                Assert.Equal(2,runtimes.Count);Assert.Equal(4,model.Completed);
            }
            return true;
        },CancellationToken.None);
    }
    [Fact] public async Task OldReplacementSettingCannotBlockSecondAutomaticRoundAndIsSavedDisabled()
    {
        var ui=UiSession.Shared;using var temp=new Scratch();
        await ui.Dispatch(async()=>
        {
            string path=Settings(temp);var store=new BenchSettingsStore(path);var saved=store.Load();
            // Reproduce a customer's old configuration without relying on the settings writer's policy.
            File.WriteAllText(path,JsonSerializer.Serialize(saved with{Motion=saved.Motion with{RepeatSameMotor=false}}));
            using var card=new SimulatedMotion();var profiles=new List<StationId>();
            await using var model=new MainWindowViewModel(path,(p,s)=>
            {
                profiles.Add(p.Station);return new BenchClient(temp.Path,s.StorageRoot,p,transport:new FakeRuntime{Profile=p,AutoContinuous=true},audio:new MemoryAudio());
            },_=>card);
            await model.ConnectMotionAsync();model.AllowRealOutputs=true;model.AutoRounds=2;
            Task run=model.RunAlternatingAsync();
            bool finished=await Task.WhenAny(run,Task.Delay(TimeSpan.FromSeconds(20)))==run;
            if(!finished)model.StopCommand.Execute(null);
            await run;
            Assert.True(finished,"同一电机的第二轮A/B循环不应等待换件。");Assert.Equal(8,model.Completed);
            Assert.Equal(new[]{StationId.A,StationId.B,StationId.A,StationId.B},profiles);
            Assert.Equal(24,card.Writes.Count);Assert.True(card.ReadInput(7));Assert.True(card.ReadInput(14));
            using var json=JsonDocument.Parse(File.ReadAllBytes(path));
            Assert.True(json.RootElement.GetProperty("Motion").GetProperty("RepeatSameMotor").GetBoolean());
            return true;
        },CancellationToken.None);
    }
    [Fact] public async Task StopDuringMotionWaitClosesRuntimeWithoutOutputOrConnectingB()
    {
        var ui=UiSession.Shared;using var temp=new Scratch();
        await ui.Dispatch(async()=>
        {
            using var card=new SimulatedMotion();card.SetInput(7,false);int connections=0;
            await using var model=new MainWindowViewModel(Settings(temp),(p,s)=>{connections++;return new BenchClient(temp.Path,s.StorageRoot,p,transport:new FakeRuntime{Profile=p},audio:new MemoryAudio());},_=>card);
            await model.ConnectMotionAsync();model.AllowRealOutputs=true;model.AutoRounds=1;Task run=model.RunAlternatingAsync();
            await CoordinatorTests.Wait(()=>connections==1&&model.Status.Contains("等待在位"));model.StopCommand.Execute(null);await run;
            Assert.Empty(card.Writes);Assert.Equal(1,connections);Assert.Equal(0,model.Completed);return true;
        },CancellationToken.None);
    }
    [Fact] public async Task WindowCloseReturnsManualFixtureAndDoesNotPersistOutputPermission()
    {
        var ui=UiSession.Shared;using var temp=new Scratch();
        await ui.Dispatch(async()=>
        {
            using var card=new SimulatedMotion();string path=Settings(temp);var model=new MainWindowViewModel(path,motionFactory:_=>card);
            await model.ConnectMotionAsync();model.AllowRealOutputs=true;await model.EnterFixtureAsync();await model.DisposeAsync();
            Assert.Equal(6,card.Writes.Count);Assert.Equal(1,card.Disposals);
            await using var reopened=new MainWindowViewModel(path);Assert.False(reopened.AllowRealOutputs);Assert.False(reopened.MotionConnected);return true;
        },CancellationToken.None);
    }
    [Fact] public async Task ClosingWithBothStationsLatchedWaitsForBothClampsBeforeSliding()
    {
        var ui=UiSession.Shared;using var temp=new Scratch();
        await ui.Dispatch(async()=>
        {
            using var card=new SimulatedMotion();var model=new MainWindowViewModel(Settings(temp),motionFactory:_=>card);
            model.CylinderTimeout=2;
            await model.ConnectMotionAsync();model.AllowRealOutputs=true;
            foreach(int n in new[]{3,2,1,6,5,4})await model.ToggleOutputAsync(n);
            card.FrozenOutput=5;Task close=model.DisposeAsync().AsTask();
            await CoordinatorTests.Wait(()=>card.Writes.Contains((5,false)));
            Assert.DoesNotContain((3,false),card.Writes);Assert.DoesNotContain((6,false),card.Writes);
            card.SetInput(10,true);card.SetInput(11,false);await close;
            Assert.Equal(new[]{1,4,2,5,3,6},card.Writes.Where(x=>!x.Enabled).Select(x=>x.Output));
            Assert.Equal(1,card.Disposals);return true;
        },CancellationToken.None);
    }
    [Theory][InlineData(1280,800)][InlineData(1680,960)]
    public async Task MotionPageRendersInExistingDashboard(int width,int height)
    {
        var ui=UiSession.Shared;using var temp=new Scratch();
        await ui.Dispatch(async()=>
        {
            await using var model=new MainWindowViewModel(Settings(temp));var window=new MainWindow(model){Width=width,Height=height};window.Show();model.MotionPageCommand.Execute(null);
            window.Measure(new Size(width,height));window.Arrange(new Rect(0,0,width,height));await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(()=>{},Avalonia.Threading.DispatcherPriority.Background);
            Assert.True(model.MotionPageVisible);Assert.False(model.IsHome);using var frame=window.CaptureRenderedFrame();Assert.NotNull(frame);
            string? output=Environment.GetEnvironmentVariable("JIEHE_TEST_ARTIFACTS");if(!string.IsNullOrEmpty(output))frame.Save(Path.Combine(output,$"motion-{width}.png"));
            await model.DisposeAsync();window.Close();return true;
        },CancellationToken.None);
    }
}
