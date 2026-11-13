using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.VisualTree;
using Algocade.Workflow.Protocol;
using Jiehe.Algocade.Core.Models;
using Jiehe.Algocade.Desktop;
using Jiehe.Algocade.Desktop.Controls;
using Jiehe.Algocade.Desktop.ViewModels;
using Jiehe.Algocade.Desktop.Views;
using Jiehe.Algocade.Infrastructure.Algocade;
using Jiehe.Algocade.Infrastructure.Persistence;
using Xunit;

namespace Jiehe.Algocade.Tests;

public static class TestApplication
{
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>().UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
}
[CollectionDefinition("AvaloniaUI", DisableParallelization = true)]
public sealed class AvaloniaUiCollection { }
[Collection("AvaloniaUI")]
public sealed class UiTests
{
    private static MainWindowViewModel Create(Scratch temp, FakeRuntime runtime, MemoryAudio audio, int station = 0)
    {
        string path = Path.Combine(temp.Path, "bench-settings.json");
        new BenchSettingsStore(path).Save(new BenchSettings { StorageRoot=temp.Path, Station=station, IntervalSeconds=0 });
        return new MainWindowViewModel(path, (profile,settings) =>
        { runtime.Profile=profile;return new BenchClient(temp.Path,settings.StorageRoot,profile,transport:runtime,audio:audio); });
    }
    [Fact] public async Task DualStationDashboardOnlyOffersStartAndStopAndRemovesDiagnosticUi()
    {
        var ui=UiSession.Shared;using var temp=new Scratch();
        await ui.Dispatch(async () =>
        {
            await using var model=Create(temp,new FakeRuntime(),new MemoryAudio());var window=new MainWindow(model);window.Show();model.Refresh();
            Assert.True(model.ConfigurationEnabled);Assert.False(model.CaptureCommand.CanExecute(null));
            var panels = window.GetVisualDescendants().OfType<StationPanel>().ToArray();
            Assert.Equal(2, panels.Length);
            Assert.Same(model.A, window.FindControl<StationPanel>("StationA")!.DataContext);
            Assert.Same(model.B, window.FindControl<StationPanel>("StationB")!.DataContext);
            Assert.Equal(4, window.GetVisualDescendants().OfType<DirectionPanel>().Count());
            Assert.False(model.SettingsVisible);
            var labels=window.GetVisualDescendants().OfType<TextBlock>().Select(t=>t.Text).ToArray();
            Assert.DoesNotContain("本次采集统计",labels);
            var log=window.FindControl<ScrollViewer>("RuntimeLogScroll")!;
            Assert.Contains(window.FindControl<Border>("SettingsPage")!,log.GetVisualAncestors());
            Assert.DoesNotContain(window.FindControl<Grid>("RealtimePage")!,log.GetVisualAncestors());
            foreach(string removed in new[]{"数据回放","历史推理","模型训练","今日统计","检测数据与业务记录"}) Assert.DoesNotContain(removed,labels);
            var buttons=window.GetVisualDescendants().OfType<Button>().Select(b=>b.Content?.ToString()).ToArray();Assert.DoesNotContain("手动联调",buttons);Assert.DoesNotContain("卡顿统计",buttons);
            Assert.Null(window.FindControl<Expander>("DiagnosticExpander"));
            Assert.Null(window.FindControl<ComboBox>("StationSelector"));
            Assert.Null(window.FindControl<StackPanel>("ManualCaptureControls"));
            Assert.Null(window.FindControl<Button>("ConnectButton"));
            Assert.Null(window.FindControl<Button>("CaptureButton"));
            Assert.Null(window.FindControl<CheckBox>("MotionEnabledCheck"));
            var controls=window.FindControl<StackPanel>("CollectionControls")!;
            Assert.Equal(new[]{"开始采集","停止"},controls.Children.OfType<Button>().Select(b=>b.Content));
            Assert.Same(model.StartCollectionCommand,window.FindControl<Button>("StartCollectionButton")!.Command);
            var retry=window.FindControl<Button>("ReconnectDevicesButton")!;
            model.SettingsCommand.Execute(null);
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(()=>{},Avalonia.Threading.DispatcherPriority.Background);
            Assert.Contains(window.FindControl<Border>("SettingsPage")!,retry.GetVisualAncestors());
            model.HomeCommand.Execute(null);
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(()=>{},Avalonia.Threading.DispatcherPriority.Background);
            foreach(var size in new[]{new Size(1680,1000),new Size(1280,800)})
            {
                window.Width=size.Width;window.Height=size.Height;
                var content=(Control)window.Content!;content.Measure(size);content.Arrange(new Rect(size));
                Assert.All(panels, panel => Assert.True(panel.Bounds.Width > 600));
                Assert.True(window.FindControl<Button>("StartCollectionButton")!.Bounds.Height >= 28);
                Assert.All(panels,p=>Assert.True(p.FindControl<Grid>("WaveformTimeAxis")!.Bounds.Width>400));
                string? output=Environment.GetEnvironmentVariable("JIEHE_TEST_ARTIFACTS");
                if(!string.IsNullOrEmpty(output)) {Directory.CreateDirectory(output);using var frame=window.CaptureRenderedFrame();Assert.NotNull(frame);frame.Save(Path.Combine(output,$"dual-dashboard-{size.Width:0}.png"));}
                Assert.All(window.GetVisualDescendants().OfType<DirectionPanel>(), panel => Assert.True(panel.FindControl<Border>("ImageArea")!.Bounds.Height >= 50, $"{size}: image area {panel.FindControl<Border>("ImageArea")!.Bounds}"));
            }
            model.SettingsCommand.Execute(null);Assert.True(model.SettingsVisible);
            model.HomeCommand.Execute(null);Assert.True(model.IsHome);
            await model.DisposeAsync();window.Close();
                    return true;
        },CancellationToken.None);
    }
    [Fact] public async Task RightWorkflowManualCapturesKeepListeningAndArchiveWithoutFakeCardHealth()
    {
        var ui=UiSession.Shared;using var temp=new Scratch();
        await ui.Dispatch(async () =>
        {
            var fake=new FakeRuntime();var audio=new MemoryAudio();await using var model=Create(temp,fake,audio,1);var window=new MainWindow(model);window.Show();
            await model.ConnectAsync();model.Refresh();Assert.False(model.ConfigurationEnabled);Assert.Contains("等待真实数据",model.CardStatus);
            Assert.Null(audio.SelectedStation);Assert.Equal(WorkflowProfile.Right,fake.Profile);
            model.SelectedStation=0; Assert.Equal(1,model.SelectedStation);
            model.SettingsCommand.Execute(null); Assert.True(model.SettingsVisible); Assert.Null(audio.SelectedStation);
            model.ExpandLogsCommand.Execute(null);Assert.True(model.LogsExpanded);Assert.True(model.SettingsVisible);Assert.False(model.IsHome);
            Assert.Null(audio.SelectedStation);Assert.DoesNotContain("stop",fake.Calls);
            model.HomeCommand.Execute(null); Assert.True(model.IsHome);Assert.False(model.LogsExpanded);
            model.ExpandLogsCommand.Execute(null);Assert.False(model.LogsExpanded);
            model.SettingsCommand.Execute(null);Assert.False(model.LogsExpanded);model.HomeCommand.Execute(null);
            model.MotionPageCommand.Execute(null);Assert.True(model.MotionPageVisible);Assert.Null(audio.SelectedStation);
            model.HomeCommand.Execute(null);Assert.DoesNotContain("stop",fake.Calls);
            var frame=new DataUpdate {RunId="run-1",EndpointId=WorkflowProfile.Right.Continuous,Sequence=1,GenerationId="continuous",Mode=UpdateMode.Append,AppendKind=AppendKind.Samples,
                Signal=new SignalBatch{SampleRateHz=51200,StartSampleIndex=0,Measurement=new Measurement{Unit="g"}}};frame.Signal.Samples.Add([.1,.2,.3,.4]);fake.Publish(frame);
            await CoordinatorTests.Wait(()=>{model.Refresh();return model.CardStatus.Contains("右工位");});Assert.Empty(audio.Heard);Assert.Empty(model.Waveform);
            model.RepeatCount=2;await model.RunCapturesAsync();model.Refresh();Assert.Equal(2,model.Completed);Assert.Contains("全部结果及落盘",model.LastTimingText);
            Assert.NotNull(model.OriginalImage);Assert.NotNull(model.OverlayImage);Assert.Equal(StationId.B,audio.SelectedStation);
            Assert.Null(model.A.Forward.Image); Assert.Null(model.A.Reverse.Image); Assert.NotNull(model.B.Forward.Image); Assert.Null(model.B.Reverse.Image);
            string forwardScope=model.B.Forward.Scope; var forwardImage=model.B.Forward.OverlayImage;
            model.SelectedDirection=1; model.RepeatCount=1; await model.RunCapturesAsync();
            Assert.Equal(forwardScope,model.B.Forward.Scope);Assert.Same(forwardImage,model.B.Forward.OverlayImage);
            Assert.NotEqual(forwardScope,model.B.Reverse.Scope);Assert.NotNull(model.B.Reverse.Image);
            model.B.Reverse.SelectedImage=0;Assert.Same(model.B.Reverse.OriginalImage,model.B.Reverse.Image);
            model.B.Reverse.SelectedImage=1;Assert.Same(model.B.Reverse.OverlayImage,model.B.Reverse.Image);
            string? output=Environment.GetEnvironmentVariable("JIEHE_TEST_ARTIFACTS");
            if(!string.IsNullOrEmpty(output)) {using var screenshot=window.CaptureRenderedFrame();Assert.NotNull(screenshot);screenshot.Save(Path.Combine(output,"dual-right-results.png"));}
            Assert.DoesNotContain("stop",fake.Calls);model.ListeningEnabled=false;Assert.Null(audio.SelectedStation);
            await model.DisconnectAsync();Assert.True(model.ConfigurationEnabled);Assert.Equal(1,fake.Disposals);
            Assert.True(File.Exists(Path.Combine(model.DiagnosticDirectory,"summary.json")));await model.DisposeAsync();window.Close();
            return true;
        },CancellationToken.None);
    }
    [Fact] public async Task SwitchingStationKeepsEachStationsDirectionalResultsAndDoesNotCrossWaveforms()
    {
        var ui=UiSession.Shared;using var temp=new Scratch();
        await ui.Dispatch(async () =>
        {
            string settingsPath=Path.Combine(temp.Path,"settings.json");
            new BenchSettingsStore(settingsPath).Save(new BenchSettings {StorageRoot=temp.Path,IntervalSeconds=0});
            var runtimes=new List<FakeRuntime>();var audios=new List<MemoryAudio>();
            await using var model=new MainWindowViewModel(settingsPath,(profile,settings)=>
            {
                var runtime=new FakeRuntime{Profile=profile};var audio=new MemoryAudio();runtimes.Add(runtime);audios.Add(audio);
                return new BenchClient(temp.Path,settings.StorageRoot,profile,transport:runtime,audio:audio);
            });
            await model.ConnectAsync();await model.RunCapturesAsync();model.Refresh();
            var leftImage=model.A.Forward.Image;Assert.NotNull(leftImage);Assert.Null(model.B.Forward.Image);
            await model.DisconnectAsync();Assert.Null(audios[0].SelectedStation);
            model.SelectedStation=1;await model.ConnectAsync();model.SelectedDirection=1;await model.RunCapturesAsync();model.Refresh();
            Assert.Same(leftImage,model.A.Forward.Image);Assert.Null(model.A.Reverse.Image);
            Assert.Null(model.B.Forward.Image);Assert.NotNull(model.B.Reverse.Image);
            Assert.False(model.A.IsConnected);Assert.True(model.B.IsConnected);Assert.Null(audios[1].SelectedStation);
            Assert.Equal(1,model.A.Completed);Assert.Equal(1,model.B.Completed);
            Assert.Equal(WorkflowProfile.Left,runtimes[0].Profile);Assert.Equal(WorkflowProfile.Right,runtimes[1].Profile);
            await model.DisconnectAsync();Assert.All(runtimes,r=>Assert.Equal(1,r.Disposals));
            return true;
        },CancellationToken.None);
    }
    [Fact] public async Task ClosingIncompleteCaptureMutesImmediatelyAndReportsMissingImageInsteadOfFalseSuccess()
    {
        var ui=UiSession.Shared;using var temp=new Scratch();
        await ui.Dispatch(async () =>
        {
            var fake=new FakeRuntime{OmitImages=true};var audio=new MemoryAudio();var model=Create(temp,fake,audio);
            await model.ConnectAsync();Task capture=model.RunCapturesAsync();await CoordinatorTests.Wait(()=>fake.Triggers==1);
            Task close=model.DisposeAsync().AsTask();Assert.Null(audio.SelectedStation);
            await Assert.ThrowsAnyAsync<Exception>(()=>close.WaitAsync(TimeSpan.FromSeconds(10)));
            await Assert.ThrowsAnyAsync<Exception>(()=>capture);Assert.Equal(0,model.Completed);Assert.Equal(1,fake.Disposals);
            string manifest=Directory.GetFiles(temp.Path,"capture.json",SearchOption.AllDirectories).Single();
            using var json=System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(manifest));Assert.False(json.RootElement.GetProperty("complete").GetBoolean());
                    return true;
        },CancellationToken.None);
    }
}
