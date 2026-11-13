using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Jiehe.Algocade.Core.Models;
using Jiehe.Algocade.Desktop;
using Jiehe.Algocade.Desktop.Controls;
using Jiehe.Algocade.Desktop.ViewModels;
using Jiehe.Algocade.Desktop.Views;
using Jiehe.Algocade.Infrastructure.Algocade;
using Jiehe.Algocade.Infrastructure.Persistence;
using Xunit;

namespace Jiehe.Algocade.Tests;

[Collection("AvaloniaUI")]
public sealed class JogUiTests
{
    private static string Settings(Scratch temp)
    {
        string path=Path.Combine(temp.Path,"settings.json");new BenchSettingsStore(path).Save(new BenchSettings
        {StorageRoot=temp.Path,IntervalSeconds=0,Motion=new(){CylinderTimeoutSeconds=.15,FixtureSettleSeconds=0,SpinupSeconds=0,RepeatSameMotor=true}});return path;
    }
    [Fact] public async Task UnconnectedAndUnarmedJogGiveClearReasonAndNeverWrite()
    {
        var ui=UiSession.Shared;using var temp=new Scratch();
        await ui.Dispatch(async()=>
        {
            using var card=new SimulatedMotion();await using var model=new MainWindowViewModel(Settings(temp),motionFactory:_=>card);
            Assert.Contains("运动卡未连接",model.MotionActionHint);await Assert.ThrowsAsync<InvalidOperationException>(()=>model.ToggleOutputAsync(1));
            await model.ConnectMotionAsync();Assert.Contains("请勾选",model.MotionActionHint);await Assert.ThrowsAsync<InvalidOperationException>(()=>model.ToggleOutputAsync(1));
            Assert.Equal(6,model.JogPoints.Count);Assert.All(model.JogPoints,p=>Assert.False(p.ToggleCommand.CanExecute(null)));Assert.Empty(card.Writes);return true;
        },CancellationToken.None);
    }
    [Theory][InlineData("permission")][InlineData("disconnect")][InlineData("close")][InlineData("stop")]
    public async Task LeavingManualJogReleasesOutputAndNeverClosesItByAssumption(string action)
    {
        var ui=UiSession.Shared;using var temp=new Scratch();
        await ui.Dispatch(async()=>
        {
            using var card=new SimulatedMotion();await using var model=new MainWindowViewModel(Settings(temp),motionFactory:_=>card);
            await model.ConnectMotionAsync();model.AllowRealOutputs=true;model.SettingsCommand.Execute(null);await model.ToggleOutputAsync(5);
            Assert.False(model.EnterFixtureCommand.CanExecute(null));Assert.False(model.AlternatingCommand.CanExecute(null));Assert.True(model.JogPoints[4].ToggleCommand.CanExecute(null));
            switch(action)
            {
                case "permission":model.AllowRealOutputs=false;break;
                case "disconnect":await model.DisconnectMotionAsync();break;
                case "close":await model.DisposeAsync();break;
                case "stop":model.StopCommand.Execute(null);break;
            }
            await CoordinatorTests.Wait(()=>card.Writes.Contains((5,false)));Assert.False(card.ReadOutput(5));
            Assert.Equal(new[]{(5,true),(5,false)},card.Writes.ToArray());return true;
        },CancellationToken.None);
    }
    [Fact] public async Task MotionStationCanBeChosenWhileAcquisitionIsConnectedAndDoesNotSwitchAudio()
    {
        var ui=UiSession.Shared;using var temp=new Scratch();
        await ui.Dispatch(async()=>
        {
            using var card=new SimulatedMotion();var audio=new MemoryAudio();var fake=new FakeRuntime();
            await using var model=new MainWindowViewModel(Settings(temp),(p,s)=>{fake.Profile=p;return new BenchClient(temp.Path,s.StorageRoot,p,transport:fake,audio:audio);},_=>card);
            await model.ConnectAsync();await model.ConnectMotionAsync();model.AllowRealOutputs=true;
            Assert.False(model.ConfigurationEnabled);Assert.True(model.MotionSelectionEnabled);model.SelectedMotionStation=1;
            Assert.Equal(0,model.SelectedStation);Assert.Null(audio.SelectedStation);Assert.Contains("B",model.EnterFixtureText);
            await model.EnterFixtureAsync();Assert.Equal(new[]{(6,true),(5,true),(4,true)},card.Writes.ToArray());
            Assert.False(model.MotionSelectionEnabled);Assert.False(model.CaptureCommand.CanExecute(null));await model.RunCapturesAsync();Assert.Equal(0,fake.Triggers);
            model.SelectedMotionStation=0;Assert.Equal(1,model.SelectedMotionStation);await model.HomeFixtureAsync();Assert.True(model.MotionSelectionEnabled);
            Assert.Null(audio.SelectedStation);return true;
        },CancellationToken.None);
    }
    [Theory][InlineData(1280,800)][InlineData(1680,1000)]
    public async Task SixSwitchesLiveInMotionPageAndClicksLatchEachOutput(int width,int height)
    {
        var ui=UiSession.Shared;using var temp=new Scratch();
        await ui.Dispatch(async()=>
        {
            using var card=new SimulatedMotion();await using var model=new MainWindowViewModel(Settings(temp),motionFactory:_=>card);
            var window=new MainWindow(model){Width=width,Height=height};window.Show();await model.ConnectMotionAsync();model.AllowRealOutputs=true;model.MotionPageCommand.Execute(null);
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(()=>{},Avalonia.Threading.DispatcherPriority.Background);
            var root=(Control)window.Content!;root.Measure(new Size(width,height));root.Arrange(new Rect(0,0,width,height));
            var buttons=window.GetVisualDescendants().OfType<Button>().Where(b=>b.Name=="OutputToggleButton").ToArray();Assert.Equal(6,buttons.Length);
            Assert.All(buttons,b=>Assert.Contains(window.FindControl<MotionPanel>("MotionPanel")!,b.GetVisualAncestors()));
            string? output=Environment.GetEnvironmentVariable("JIEHE_TEST_ARTIFACTS");
            using(var before=window.CaptureRenderedFrame()){if(!string.IsNullOrEmpty(output))before!.Save(Path.Combine(output,$"jog-before-{width}.png"));}
            var expected=new List<(int,bool)>();
            foreach(var button in buttons)
            {
                int number=((OutputJogPointViewModel)button.DataContext!).Number;var point=button.TranslatePoint(new Point(button.Bounds.Width/2,button.Bounds.Height/2),window)!.Value;
                Assert.True(button.IsEffectivelyEnabled,$"OUT{number}: {model.MotionActionHint}");
                window.MouseMove(point);window.MouseDown(point,MouseButton.Left);window.MouseUp(point,MouseButton.Left);
                await CoordinatorTests.Wait(()=>card.ReadOutput(number)&&model.CanToggleOutputs);window.MouseMove(new Point(5,5));Assert.True(card.ReadOutput(number));expected.Add((number,true));
            }
            Assert.Equal(6,card.Writes.Count);Assert.All(Enumerable.Range(1,6),n=>Assert.True(card.ReadOutput(n)));
            foreach(var button in buttons)
            {
                int number=((OutputJogPointViewModel)button.DataContext!).Number;var point=button.TranslatePoint(new Point(button.Bounds.Width/2,button.Bounds.Height/2),window)!.Value;
                window.MouseMove(point);window.MouseDown(point,MouseButton.Left);window.MouseUp(point,MouseButton.Left);
                await CoordinatorTests.Wait(()=>!card.ReadOutput(number)&&model.CanToggleOutputs);expected.Add((number,false));
            }
            Assert.Equal(expected,card.Writes.ToArray());
            model.Refresh();await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(()=>{},Avalonia.Threading.DispatcherPriority.Background);
            if(!string.IsNullOrEmpty(output)){using var frame=window.CaptureRenderedFrame();Assert.NotNull(frame);frame.Save(Path.Combine(output,$"output-switches-{width}.png"));}
            model.MotionPageCommand.Execute(null);await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(()=>{},Avalonia.Threading.DispatcherPriority.Background);
            Assert.Null(window.FindControl<StackPanel>("ManualCaptureControls"));
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<Button>(),b=>Equals(b.Content,"卡顿统计"));
            var selector=window.GetVisualDescendants().OfType<ComboBox>().Single(b=>b.Name=="MotionStationSelector");selector.SelectedIndex=1;Assert.Equal(1,model.SelectedMotionStation);
            selector.SelectedIndex=0;var cardB=window.GetVisualDescendants().OfType<Border>().Single(b=>b.Name=="MotionBCard");
            using(var frame=window.CaptureRenderedFrame()){}
            var selectPoint=cardB.TranslatePoint(new Point(40,25),window)!.Value;window.MouseMove(selectPoint);window.MouseDown(selectPoint,MouseButton.Left);window.MouseUp(selectPoint,MouseButton.Left);
            Assert.Equal(1,model.SelectedMotionStation);Assert.True(model.MotionB.IsSelected);Assert.False(model.MotionA.IsSelected);Assert.Contains("B",model.EnterFixtureText);
            await model.DisposeAsync();window.Close();return true;
        },CancellationToken.None);
    }
    [Fact] public async Task PageChangesAndFocusChangesDoNotTurnOffLatchedOutputs()
    {
        var ui=UiSession.Shared;using var temp=new Scratch();
        await ui.Dispatch(async()=>
        {
            using var card=new SimulatedMotion();await using var model=new MainWindowViewModel(Settings(temp),motionFactory:_=>card);
            var window=new MainWindow(model);window.Show();await model.ConnectMotionAsync();model.AllowRealOutputs=true;model.MotionPageCommand.Execute(null);
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(()=>{},Avalonia.Threading.DispatcherPriority.Background);using(var frame=window.CaptureRenderedFrame()){}
            var button=window.GetVisualDescendants().OfType<Button>().First(b=>b.Name=="OutputToggleButton");button.Focus();
            window.KeyPress(Key.Space,RawInputModifiers.None,PhysicalKey.Space," ");window.KeyRelease(Key.Space,RawInputModifiers.None,PhysicalKey.Space," ");
            await CoordinatorTests.Wait(()=>card.ReadOutput(1));
            model.SettingsCommand.Execute(null);model.HomeCommand.Execute(null);window.FindControl<Button>("StopCollectionButton")!.Focus();
            Assert.True(card.ReadOutput(1));Assert.Single(card.Writes);await model.EndOutputJogAsync();Assert.False(card.ReadOutput(1));
            await model.DisposeAsync();window.Close();return true;
        },CancellationToken.None);
    }
    [Fact] public async Task WaitingForPresenceIsShownAndDoesNotSilentlyPretendToMove()
    {
        var ui=UiSession.Shared;using var temp=new Scratch();
        await ui.Dispatch(async()=>
        {
            using var card=new SimulatedMotion();card.SetInput(14,false);await using var model=new MainWindowViewModel(Settings(temp),motionFactory:_=>card);
            await model.ConnectMotionAsync();model.AllowRealOutputs=true;model.SelectedMotionStation=1;Task enter=model.EnterFixtureAsync();
            await CoordinatorTests.Wait(()=>{model.Refresh();return model.MotionDetail.Contains("IN14");});Assert.Empty(card.Writes);
            model.StopCommand.Execute(null);await enter;Assert.Contains("已停止",model.MotionDetail);Assert.Empty(card.Writes);return true;
        },CancellationToken.None);
    }
    [Fact] public async Task IoPollingFailureReleasesJogAndPreventsAnotherOnRequest()
    {
        var ui=UiSession.Shared;using var temp=new Scratch();
        await ui.Dispatch(async()=>
        {
            using var card=new SimulatedMotion();await using var model=new MainWindowViewModel(Settings(temp),motionFactory:_=>card);
            await model.ConnectMotionAsync();model.AllowRealOutputs=true;await model.ToggleOutputAsync(6);card.FailSnapshot=true;
            await CoordinatorTests.Wait(()=>card.Writes.Contains((6,false)));model.Refresh();Assert.False(card.ReadOutput(6));Assert.Contains("IO",model.MotionStatus);
            await Assert.ThrowsAsync<IOException>(()=>model.ToggleOutputAsync(1));Assert.DoesNotContain((1,true),card.Writes);card.FailSnapshot=false;return true;
        },CancellationToken.None);
    }
    [Fact] public async Task CloseAllAlsoClosesOutputsThatWereOnBeforeConnection()
    {
        var ui=UiSession.Shared;using var temp=new Scratch();
        await ui.Dispatch(async()=>
        {
            using var card=new SimulatedMotion();card.WriteOutput(3,true);card.WriteOutput(6,true);while(card.Writes.TryDequeue(out _)){}
            await using var model=new MainWindowViewModel(Settings(temp),motionFactory:_=>card);await model.ConnectMotionAsync();await model.TurnAllOutputsOffAsync();
            Assert.All(Enumerable.Range(1,6),n=>Assert.False(card.ReadOutput(n)));Assert.Equal(new[]{(1,false),(4,false),(2,false),(5,false),(3,false),(6,false)},card.Writes.ToArray());return true;
        },CancellationToken.None);
    }
}
