using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.VisualTree;
using Jiehe.Algocade.Core.Models;
using Jiehe.Algocade.Desktop;
using Jiehe.Algocade.Desktop.ViewModels;
using Jiehe.Algocade.Infrastructure.Algocade;
using Jiehe.Algocade.Infrastructure.Persistence;
using Xunit;

namespace Jiehe.Algocade.Tests;

[Collection("AvaloniaUI")]
public sealed class EmptyFixtureUiTests
{
    private static string Settings(Scratch temp,double timeout=.15)
    {
        string path=Path.Combine(temp.Path,"settings.json");new BenchSettingsStore(path).Save(new BenchSettings
        {StorageRoot=temp.Path,IntervalSeconds=0,Motion=new(){Enabled=true,CylinderTimeoutSeconds=timeout,FixtureSettleSeconds=0,SpinupSeconds=0}});return path;
    }
    [Theory][InlineData(0)][InlineData(1)]
    public async Task ManualEmptyModeWorksForBothStationsAndIsLockedUntilHome(int selected)
    {
        var ui=UiSession.Shared;using var temp=new Scratch();
        await ui.Dispatch(async()=>
        {
            using var card=new SimulatedMotion();card.SetInput(7,false);card.SetInput(14,false);
            await using var model=new MainWindowViewModel(Settings(temp),motionFactory:_=>card);await model.ConnectMotionAsync();model.AllowRealOutputs=true;
            model.SelectedMotionStation=selected;Assert.False(model.EmptyFixtureTest);model.EmptyFixtureTest=true;Assert.Contains("空载",model.EnterFixtureText);
            Assert.False(model.AlternatingCommand.CanExecute(null));await model.EnterFixtureAsync();model.EmptyFixtureTest=false;Assert.True(model.EmptyFixtureTest);
            int first=selected==0?1:4;Assert.Equal(new[]{(first+2,true),(first+1,true),(first,true)},card.Writes.ToArray());
            await model.HomeFixtureAsync();Assert.True(model.MotionSelectionEnabled);model.EmptyFixtureTest=false;Assert.False(model.EmptyFixtureTest);Assert.True(model.AlternatingCommand.CanExecute(null));return true;
        },CancellationToken.None);
    }
    [Fact] public async Task EmptyModeCannotCaptureAndIsNeverPersisted()
    {
        var ui=UiSession.Shared;using var temp=new Scratch();
        await ui.Dispatch(async()=>
        {
            string path=Settings(temp);using var card=new SimulatedMotion();card.SetInput(7,false);var fake=new FakeRuntime();var audio=new MemoryAudio();
            await using var model=new MainWindowViewModel(path,(p,s)=>{fake.Profile=p;return new BenchClient(temp.Path,s.StorageRoot,p,transport:fake,audio:audio);},_=>card);
            await model.ConnectAsync();await model.ConnectMotionAsync();model.AllowRealOutputs=true;model.EmptyFixtureTest=true;await model.EnterFixtureAsync();
            Assert.False(model.CaptureCommand.CanExecute(null));await model.RunCapturesAsync();Assert.Equal(0,fake.Triggers);Assert.Null(audio.SelectedStation);
            await model.HomeFixtureAsync();await model.DisconnectAsync();model.SaveSettingsCommand.Execute(null);
            Assert.DoesNotContain("EmptyFixtureTest",File.ReadAllText(path));await using var reopened=new MainWindowViewModel(path);Assert.False(reopened.EmptyFixtureTest);return true;
        },CancellationToken.None);
    }
    [Fact] public async Task ReturningToNormalModeStillRequiresPresenceBeforeAutomaticMotion()
    {
        var ui=UiSession.Shared;using var temp=new Scratch();
        await ui.Dispatch(async()=>
        {
            using var card=new SimulatedMotion();card.SetInput(7,false);int connects=0;
            await using var model=new MainWindowViewModel(Settings(temp),(p,s)=>{connects++;return new BenchClient(temp.Path,s.StorageRoot,p,transport:new FakeRuntime{Profile=p},audio:new MemoryAudio());},_=>card);
            await model.ConnectMotionAsync();model.AllowRealOutputs=true;model.EmptyFixtureTest=true;
            await Assert.ThrowsAsync<InvalidOperationException>(()=>model.RunAlternatingAsync());Assert.Equal(0,connects);
            model.EmptyFixtureTest=false;model.AutoRounds=1;Task run=model.RunAlternatingAsync();await CoordinatorTests.Wait(()=>connects==1&&model.Status.Contains("等待在位"));
            Assert.Empty(card.Writes);model.StopCommand.Execute(null);await run;Assert.Empty(card.Writes);return true;
        },CancellationToken.None);
    }
    [Fact] public async Task StopDuringEmptySlideWaitHomesPartialMotionWithoutCancellationError()
    {
        var ui=UiSession.Shared;using var temp=new Scratch();
        await ui.Dispatch(async()=>
        {
            using var card=new SimulatedMotion{FrozenOutput=3};card.SetInput(7,false);
            await using var model=new MainWindowViewModel(Settings(temp,5),motionFactory:_=>card);await model.ConnectMotionAsync();model.AllowRealOutputs=true;model.EmptyFixtureTest=true;
            Task enter=model.EnterFixtureAsync();await CoordinatorTests.Wait(()=>card.Writes.Contains((3,true)));model.StopCommand.Execute(null);await enter;
            Assert.Equal(new[]{(3,true),(1,false),(2,false),(3,false)},card.Writes.ToArray());Assert.Contains("已停止",model.MotionDetail);Assert.DoesNotContain("canceled",model.Status);return true;
        },CancellationToken.None);
    }
    [Fact] public async Task EmptyFixtureCheckboxIsAvailableAfterCardConnection()
    {
        var ui=UiSession.Shared;using var temp=new Scratch();
        await ui.Dispatch(async()=>
        {
            using var card=new SimulatedMotion();await using var model=new MainWindowViewModel(Settings(temp),motionFactory:_=>card);
            var window=new MainWindow(model);window.Show();await model.ConnectMotionAsync();model.MotionPageCommand.Execute(null);
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(()=>{},Avalonia.Threading.DispatcherPriority.Background);
            var checkbox=window.GetVisualDescendants().OfType<CheckBox>().Single(c=>c.Name=="EmptyFixtureTestCheck");Assert.True(checkbox.IsEffectivelyEnabled);checkbox.IsChecked=true;
            Assert.True(model.EmptyFixtureTest);using var frame=window.CaptureRenderedFrame();Assert.NotNull(frame);string? output=Environment.GetEnvironmentVariable("JIEHE_TEST_ARTIFACTS");if(!string.IsNullOrEmpty(output))frame.Save(Path.Combine(output,"empty-fixture-mode.png"));
            await model.DisposeAsync();window.Close();return true;
        },CancellationToken.None);
    }
}
