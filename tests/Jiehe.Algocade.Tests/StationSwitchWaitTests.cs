using System.Diagnostics;
using Avalonia.Controls;
using Jiehe.Algocade.Core.Models;
using Jiehe.Algocade.Desktop;
using Jiehe.Algocade.Desktop.ViewModels;
using Jiehe.Algocade.Infrastructure.Algocade;
using Jiehe.Algocade.Infrastructure.Persistence;
using Xunit;

namespace Jiehe.Algocade.Tests;

public sealed class StationSwitchWaitSettingsTests
{
    [Theory][InlineData(0)][InlineData(.5)][InlineData(600)]
    public void SwitchWaitUsesExistingSavedIntervalAndAcceptsBoundaries(double seconds)
    {
        using var temp=new Scratch();var store=new BenchSettingsStore(Path.Combine(temp.Path,"settings.json"));
        store.Save(new(){StorageRoot=temp.Path,IntervalSeconds=seconds});Assert.Equal(seconds,store.Load().IntervalSeconds);
    }
    [Theory][InlineData(-.1)][InlineData(600.1)][InlineData(double.NaN)][InlineData(double.PositiveInfinity)]
    public void InvalidSwitchWaitCannotStartTheFlow(double seconds)=>Assert.Throws<ArgumentException>(()=>new BenchSettings{IntervalSeconds=seconds}.Validate());
}

[Collection("AvaloniaUI")]
public sealed class StationSwitchWaitUiTests
{
    private static string Settings(Scratch temp,double seconds)
    {
        string path=Path.Combine(temp.Path,"settings.json");new BenchSettingsStore(path).Save(new(){StorageRoot=temp.Path,AutoRounds=2,
            IntervalSeconds=seconds,ReverseWaitSeconds=0,Motion=new(){Enabled=true,CylinderTimeoutSeconds=.5,FixtureSettleSeconds=0}});return path;
    }
    [Fact] public async Task SwitchWaitCanBeEditedSavedAndReloadedFromParameters()
    {
        using var temp=new Scratch();await UiSession.Shared.Dispatch(async()=>
        {
            string path=Settings(temp,10);await using var model=new MainWindowViewModel(path,svm:new MemorySvm());
            var window=new MainWindow(model){Width=1280,Height=800};window.Show();model.SettingsCommand.Execute(null);
            var input=window.FindControl<NumericUpDown>("StationSwitchWaitInput");Assert.NotNull(input);Assert.Equal(10m,input.Value);
            input.Value=12.5m;model.SaveSettingsCommand.Execute(null);Assert.Equal(12.5,new BenchSettingsStore(path).Load().IntervalSeconds);
            await model.DisposeAsync();window.Close();return true;
        },CancellationToken.None);
    }
    [Theory][InlineData(0)][InlineData(.35)]
    public async Task EverySwitchWaitsAfterHomeAndClientShutdownBeforeNextConnection(double seconds)
    {
        using var temp=new Scratch();await UiSession.Shared.Dispatch(async()=>
        {
            using var card=new SimulatedMotion();var wall=Stopwatch.StartNew();var profiles=new List<StationId>();var audio=new List<MemoryAudio>();
            var waits=new List<string>();double waitStart=0;bool inWait=false;
            await using var model=new MainWindowViewModel(Settings(temp,seconds),(p,s)=>
            {
                if(profiles.Count>0&&seconds>0){Assert.True(inWait);Assert.True(wall.Elapsed.TotalSeconds-waitStart>=seconds-.025);}
                inWait=false;profiles.Add(p.Station);var heard=new MemoryAudio();audio.Add(heard);
                return new BenchClient(temp.Path,s.StorageRoot,p,transport:new FakeRuntime{Profile=p,AutoContinuous=true,ThreeSecondSvmSignal=true,FixedPrediction=true},audio:heard);
            },_=>card,new MemorySvm());
            model.PropertyChanged+=(_,e)=>
            {
                if(e.PropertyName!=nameof(model.Status)||!model.Status.StartsWith("工位切换等待："))return;
                if(!inWait){inWait=true;waitStart=wall.Elapsed.TotalSeconds;waits.Add(model.Status.Contains("A→B")?"A→B":"B→A");}
                Assert.All(card.ReadSnapshot().A.Outputs,on=>Assert.False(on));Assert.All(card.ReadSnapshot().B.Outputs,on=>Assert.False(on));
                Assert.All(audio,x=>Assert.Null(x.SelectedStation));Assert.False(model.CaptureSettingsEnabled);
            };
            await model.StartCollectionAsync();
            Assert.Equal(new[]{StationId.A,StationId.B,StationId.A,StationId.B},profiles);Assert.Equal(8,model.Completed);
            if(seconds>0)Assert.Equal(new[]{"A→B","B→A","A→B"},waits);else Assert.Empty(waits);
            Assert.Equal(24,card.Writes.Count);return true;
        },CancellationToken.None);
    }
    [Theory][InlineData("A→B",1)][InlineData("B→A",2)]
    public async Task StopDuringEitherSwitchDoesNotConnectOrMoveTheNextStation(string direction,int stationCount)
    {
        using var temp=new Scratch();await UiSession.Shared.Dispatch(async()=>
        {
            using var card=new SimulatedMotion();var profiles=new List<StationId>();
            await using var model=new MainWindowViewModel(Settings(temp,.1),(p,s)=>
            {
                profiles.Add(p.Station);return new BenchClient(temp.Path,s.StorageRoot,p,
                    transport:new FakeRuntime{Profile=p,AutoContinuous=true,ThreeSecondSvmSignal=true},audio:new MemoryAudio());
            },_=>card,new MemorySvm());
            bool stopped=false;model.PropertyChanged+=(_,e)=>
            {
                if(!stopped&&e.PropertyName==nameof(model.Status)&&model.Status.StartsWith("工位切换等待：")&&model.Status.Contains(direction))
                {stopped=true;model.StopCommand.Execute(null);}
            };
            await model.StartCollectionAsync();await model.StopCompletion;
            Assert.True(stopped);Assert.Equal(stationCount,profiles.Count);Assert.Equal(stationCount*2,model.Completed);Assert.Equal(stationCount*6,card.Writes.Count);
            Assert.All(card.ReadSnapshot().A.Outputs,on=>Assert.False(on));Assert.All(card.ReadSnapshot().B.Outputs,on=>Assert.False(on));return true;
        },CancellationToken.None);
    }
}
