using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.VisualTree;
using System.Diagnostics;
using Jiehe.Algocade.Core.Models;
using Jiehe.Algocade.Desktop;
using Jiehe.Algocade.Desktop.ViewModels;
using Jiehe.Algocade.Infrastructure.Algocade;
using Jiehe.Algocade.Infrastructure.Persistence;
using Xunit;

namespace Jiehe.Algocade.Tests;

[Collection("AvaloniaUI")]
public sealed class DirectStabilityUiTests
{
    private static string LegacySettings(Scratch temp)
    {
        string path=Path.Combine(temp.Path,"settings.json");new BenchSettingsStore(path).Save(new(){StorageRoot=temp.Path,AutoRounds=1,IntervalSeconds=0,
            Motion=new(){Enabled=true,CylinderTimeoutSeconds=.5,FixtureSettleSeconds=.25,SpinupSeconds=60}});return path;
    }
    [Fact] public async Task LegacySpinupCannotHoldEitherStationButWorkPositionDelayAndStabilityArePreserved()
    {
        using var temp=new Scratch();var ui=UiSession.Shared;
        await ui.Dispatch(async()=>
        {
            string path=LegacySettings(temp);using var card=new SimulatedMotion();var runtimes=new List<FakeRuntime>();var snapshots=new List<BenchSettings>();var audio=new List<MemoryAudio>();
            var wall=Stopwatch.StartNew();long probeAt=0;card.AfterWrite=(n,on)=>{if(n==1&&on)Interlocked.Exchange(ref probeAt,wall.ElapsedMilliseconds);};
            await using var model=new MainWindowViewModel(path,(p,s)=>
            {
                snapshots.Add(s);var fake=new FakeRuntime{Profile=p,AutoContinuous=true,AutoContinuousSlope=p.Station==StationId.A?4:0};runtimes.Add(fake);
                var heard=new MemoryAudio();audio.Add(heard);return new BenchClient(temp.Path,s.StorageRoot,p,transport:fake,audio:heard);
            },_=>card);
            Task run=model.StartCollectionAsync();
            try
            {
                await CoordinatorTests.Wait(()=>{model.Refresh();return model.A.RunStage==StationRunStage.Stabilizing;});
                Assert.True(wall.ElapsedMilliseconds-Interlocked.Read(ref probeAt)>=230,"工作位确认后的0.25秒等待必须保留。");
                Assert.Equal(0,runtimes[0].Triggers);Assert.Null(audio[0].SelectedStation);Assert.Empty(model.A.Waveform);
                Assert.True(card.ReadOutput(1));runtimes[0].AutoContinuousSlope=0;
                await run.WaitAsync(TimeSpan.FromSeconds(12));Assert.Equal(4,model.Completed);Assert.Equal(2,runtimes.Count);
                Assert.All(snapshots,s=>{Assert.Equal(0,s.Motion.SpinupSeconds);Assert.Equal(.25,s.Motion.FixtureSettleSeconds);});
                var saved=new BenchSettingsStore(path).Load();Assert.Equal(0,saved.Motion.SpinupSeconds);Assert.Equal(.25,saved.Motion.FixtureSettleSeconds);
            }
            finally
            {
                if(!run.IsCompleted){model.StopCommand.Execute(null);await run;await model.StopCompletion;}
            }
            return true;
        },CancellationToken.None);
    }
    [Fact] public async Task WorkDelayStaysInMotionPageAndDirectionDelaysAreEditableInParameters()
    {
        using var temp=new Scratch();var ui=UiSession.Shared;
        await ui.Dispatch(async()=>
        {
            await using var model=new MainWindowViewModel(LegacySettings(temp));var window=new MainWindow(model){Width=1280,Height=800};window.Show();
            model.MotionPageCommand.Execute(null);using(var frame=window.CaptureRenderedFrame()){}
            var labels=window.GetVisualDescendants().OfType<TextBlock>().Select(x=>x.Text??"").ToArray();
            Assert.DoesNotContain(labels,x=>x.Contains("升速"));Assert.Contains("工作位确认后等待/s",labels);
            Assert.Equal(.25m,window.FindControl<Jiehe.Algocade.Desktop.Views.MotionPanel>("MotionPanel")!.FindControl<NumericUpDown>("WorkPositionWaitInput")!.Value);
            model.SettingsCommand.Execute(null);
            window.FindControl<NumericUpDown>("ForwardWaitInput")!.Value=.4m;window.FindControl<NumericUpDown>("ReverseWaitInput")!.Value=1.25m;
            model.SaveSettingsCommand.Execute(null);var saved=new BenchSettingsStore(Path.Combine(temp.Path,"settings.json")).Load();
            Assert.Equal(.4,saved.ForwardWaitSeconds);Assert.Equal(1.25,saved.ReverseWaitSeconds);Assert.Equal(.25,saved.Motion.FixtureSettleSeconds);
            Assert.Contains("气缸到位超时/s",labels);await model.DisposeAsync();window.Close();return true;
        },CancellationToken.None);
    }
}
