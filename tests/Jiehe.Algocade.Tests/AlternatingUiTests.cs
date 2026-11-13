using System.Text.Json;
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
public sealed class AlternatingUiTests
{
    private static string Settings(Scratch temp)
    {
        string path=Path.Combine(temp.Path,"settings.json");new BenchSettingsStore(path).Save(new BenchSettings{StorageRoot=temp.Path,IntervalSeconds=0});return path;
    }
    [Fact] public async Task TwoPairsRunInOrderWithTwoDirectionsEachAndPersistTimes()
    {
        var ui=UiSession.Shared;using var temp=new Scratch();
        await ui.Dispatch(async()=>
        {
            var runtimes=new List<FakeRuntime>();var heard=new List<MemoryAudio>();
            await using var model=new MainWindowViewModel(Settings(temp),(profile,settings)=>
            {
                if(runtimes.Count>0)Assert.Equal(1,runtimes[^1].Disposals);
                var fake=new FakeRuntime{Profile=profile,AutoContinuous=true};var audio=new MemoryAudio();runtimes.Add(fake);heard.Add(audio);
                return new BenchClient(temp.Path,settings.StorageRoot,profile,transport:fake,audio:audio);
            });
            model.AutoRounds=2;await model.RunAlternatingAsync();model.Refresh();
            Assert.Equal(new[]{StationId.A,StationId.B,StationId.A,StationId.B},runtimes.Select(x=>x.Profile!.Station));
            Assert.All(runtimes,r=>{Assert.Equal(2,r.Triggers);Assert.Equal(1,r.Disposals);});Assert.All(heard,a=>{Assert.Null(a.SelectedStation);Assert.Equal(100,a.Gain);});
            Assert.Equal(8,model.Completed);Assert.NotNull(model.A.Forward.Image);Assert.NotNull(model.A.Reverse.Image);Assert.NotNull(model.B.Forward.Image);Assert.NotNull(model.B.Reverse.Image);
            Assert.Equal(3,File.ReadAllLines(Path.Combine(model.AutomaticDirectory,"rounds.csv")).Length);
            using var summary=JsonDocument.Parse(File.ReadAllBytes(Path.Combine(model.AutomaticDirectory,"summary.json")));
            Assert.Equal(2,summary.RootElement.GetProperty("complete_rounds").GetInt32());Assert.True(summary.RootElement.GetProperty("finished").GetBoolean());
            var visits=File.ReadAllLines(Path.Combine(model.AutomaticDirectory,"stations.jsonl"));Assert.Equal(4,visits.Length);
            foreach(var line in visits)
            {
                using var station=JsonDocument.Parse(line);var value=station.RootElement;
                Assert.Equal(2,value.GetProperty("Segments").GetArrayLength());
                Assert.InRange(value.GetProperty("ChangeoverMs").GetDouble(),1950,4000);
                Assert.True(value.GetProperty("AnalysisCompleteMs").GetDouble()>=value.GetProperty("AcquisitionMs").GetDouble()-2);
            }
            return true;
        },CancellationToken.None);
    }
    [Fact] public async Task StopDuringChangeoverKeepsForwardDataAndDoesNotConnectRight()
    {
        var ui=UiSession.Shared;using var temp=new Scratch();
        await ui.Dispatch(async()=>
        {
            var runtimes=new List<FakeRuntime>();
            await using var model=new MainWindowViewModel(Settings(temp),(p,s)=>
            {var fake=new FakeRuntime{Profile=p,AutoContinuous=true};runtimes.Add(fake);return new BenchClient(temp.Path,s.StorageRoot,p,transport:fake,audio:new MemoryAudio());});
            model.AutoRounds=0;Task run=model.RunAlternatingAsync();
            await CoordinatorTests.Wait(()=>model.A.Forward.Image is not null);model.StopCommand.Execute(null);await run;
            Assert.Single(runtimes);Assert.Equal(1,runtimes[0].Triggers);Assert.NotNull(model.A.Forward.Image);Assert.Null(model.A.Reverse.Image);
            using var round=JsonDocument.Parse(File.ReadAllLines(Path.Combine(model.AutomaticDirectory,"rounds.jsonl")).Single());
            Assert.False(round.RootElement.GetProperty("Complete").GetBoolean());Assert.True(round.RootElement.GetProperty("Cancelled").GetBoolean());
            using var summary=JsonDocument.Parse(File.ReadAllBytes(Path.Combine(model.AutomaticDirectory,"summary.json")));
            Assert.Equal(JsonValueKind.Null,summary.RootElement.GetProperty("average_pair_total_ms").ValueKind);
            return true;
        },CancellationToken.None);
    }
    [Fact] public async Task ConnectFailurePersistsFullErrorAndFailedVisitAndDoesNotPretendCyclePassed()
    {
        var ui=UiSession.Shared;using var temp=new Scratch();
        await ui.Dispatch(async()=>
        {
            int creates=0;await using var model=new MainWindowViewModel(Settings(temp),(p,s)=>
            {
                creates++;return new BenchClient(temp.Path,s.StorageRoot,p,transport:new FakeRuntime{Profile=p,ConnectHook=_=>throw new IOException("DllNotFoundException: onnxruntime.dll\n完整异常行")},audio:new MemoryAudio());
            });
            model.AutoRounds=2;var error=await Assert.ThrowsAsync<IOException>(()=>model.RunAlternatingAsync());model.Error(error);Assert.Equal(1,creates);
            var lines=File.ReadAllLines(Path.Combine(model.AutomaticDirectory,"stations.jsonl"));Assert.Single(lines);
            using var station=JsonDocument.Parse(lines[0]);Assert.False(station.RootElement.GetProperty("Complete").GetBoolean());
            using var summary=JsonDocument.Parse(File.ReadAllBytes(Path.Combine(model.AutomaticDirectory,"summary.json")));Assert.Equal(0,summary.RootElement.GetProperty("complete_rounds").GetInt32());
            await model.DisposeAsync();Assert.Contains("完整异常行",await File.ReadAllTextAsync(model.ErrorLogFilePath));
            Assert.DoesNotContain("完整异常行",await File.ReadAllTextAsync(model.LogFilePath));
            return true;
        },CancellationToken.None);
    }
    [Theory][InlineData(1280,800)][InlineData(1680,1000)]
    public async Task SettingsLogWrapsScrollsAndExpandsWithoutReturningToDashboard(int width,int height)
    {
        var ui=UiSession.Shared;using var temp=new Scratch();
        await ui.Dispatch(async()=>
        {
            await using var model=new MainWindowViewModel(Settings(temp));var window=new MainWindow(model){Width=width,Height=height};window.Show();
            for(int i=0;i<60;i++)model.Error(new IOException($"日志{i:000}："+new string('长',130)));
            model.Refresh();Assert.True(model.IsHome);model.SettingsCommand.Execute(null);
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(()=>{},Avalonia.Threading.DispatcherPriority.Background);
            var root=(Control)window.Content!;root.Measure(new Size(width,height));root.Arrange(new Rect(0,0,width,height));
            var viewer=window.FindControl<ScrollViewer>("RuntimeLogScroll")!;Assert.True(viewer.Extent.Height>viewer.Viewport.Height,$"Extent={viewer.Extent}; viewport={viewer.Viewport}; settingsVisible={model.SettingsVisible}; logLines={model.Logs.Count}");
            Assert.True(viewer.Viewport.Height>300,$"Log viewport: {viewer.Viewport}");Assert.True(viewer.Viewport.Width>400);
            Assert.Contains(window.FindControl<Border>("SettingsPage")!,viewer.GetVisualAncestors());
            viewer.Offset=new Vector(0,100);Assert.True(viewer.Offset.Y>0);Assert.True(File.Exists(model.LogFilePath));
            string? output=Environment.GetEnvironmentVariable("JIEHE_TEST_ARTIFACTS");
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(()=>{},Avalonia.Threading.DispatcherPriority.Background);
            if(!string.IsNullOrEmpty(output)){using var settingsFrame=window.CaptureRenderedFrame();Assert.NotNull(settingsFrame);settingsFrame.Save(Path.Combine(output,$"settings-log-{width}.png"));}
            model.ExpandLogsCommand.Execute(null);root.Measure(new Size(width,height));root.Arrange(new Rect(0,0,width,height));Assert.True(model.LogsExpanded);Assert.True(model.SettingsVisible);Assert.False(model.IsHome);
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(()=>{},Avalonia.Threading.DispatcherPriority.Background);
            using var frame=window.CaptureRenderedFrame();Assert.NotNull(frame);
            if(!string.IsNullOrEmpty(output))frame.Save(Path.Combine(output,$"expanded-runtime-log-{width}.png"));
            Assert.True(window.FindControl<ScrollViewer>("ExpandedLogScroll")!.Viewport.Height>300,$"Expanded viewport: {window.FindControl<ScrollViewer>("ExpandedLogScroll")!.Viewport}");
            model.ExpandLogsCommand.Execute(null);Assert.False(model.LogsExpanded);Assert.True(model.SettingsVisible);
            model.HomeCommand.Execute(null);Assert.True(model.IsHome);Assert.False(model.LogsExpanded);
            await model.DisposeAsync();window.Close();return true;
        },CancellationToken.None);
    }
}
