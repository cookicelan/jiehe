using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Jiehe.Algocade.Core;
using Jiehe.Algocade.Core.Models;
using Jiehe.Algocade.Desktop;
using Jiehe.Algocade.Desktop.ViewModels;
using Jiehe.Algocade.Desktop.Views;
using Jiehe.Algocade.Infrastructure.Algocade;
using Jiehe.Algocade.Infrastructure.Compatibility;
using Jiehe.Algocade.Infrastructure.Persistence;
using Xunit;

namespace Jiehe.Algocade.Tests;

[Collection("AvaloniaUI")]
public sealed class StationAnalysisUiTests
{
    [Fact] public async Task SlowSvmNeverHoldsNextStationMotionAudioOrCaptureAndScoresOnlyGoToDailyLog()
    {
        var ui=UiSession.Shared;using var temp=new Scratch();
        await ui.Dispatch(async()=>
        {
            string settings=Path.Combine(temp.Path,"settings.json");new BenchSettingsStore(settings).Save(new(){StorageRoot=temp.Path,AutoRounds=1,IntervalSeconds=0,
                Motion=new(){Enabled=true,FixtureSettleSeconds=0,SpinupSeconds=0,CylinderTimeoutSeconds=.5,RepeatSameMotor=true}});
            using var card=new SimulatedMotion();var gate=new TaskCompletionSource<SvmResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            var svm=new MemorySvm{Hook=ct=>gate.Task.WaitAsync(ct)};var runtimes=new List<FakeRuntime>();var audio=new List<MemoryAudio>();
            await using var model=new MainWindowViewModel(settings,(p,s)=>{
                var fake=new FakeRuntime{Profile=p,AutoContinuous=true,ThreeSecondSvmSignal=true,FixedPrediction=true};runtimes.Add(fake);var heard=new MemoryAudio();audio.Add(heard);
                return new BenchClient(temp.Path,s.StorageRoot,p,transport:fake,audio:heard);
            },_=>card,svm);
            await model.StartCollectionAsync().WaitAsync(TimeSpan.FromSeconds(15));model.Refresh();
            Assert.Equal(4,model.Completed);Assert.Equal(2,runtimes.Count);Assert.Equal(1,svm.Calls);
            Assert.False(card.ReadOutput(1));Assert.False(card.ReadOutput(4));Assert.All(audio,a=>{Assert.NotEmpty(a.Heard);Assert.Null(a.SelectedStation);});
            Assert.Equal("分析中",model.A.Result);Assert.Equal("综合指标分类：推理中",model.B.SvmText);
            gate.SetResult(new(false,1.234567890123,"高置信NG"){Thresholds=[-2,-1,0,.5,1]});
            await CoordinatorTests.Wait(()=>{model.Refresh();return model.A.SvmText=="综合指标分类：高置信NG"&&model.B.SvmText=="综合指标分类：高置信NG";});
            Assert.Equal("NG",model.A.Result);Assert.Equal("NG",model.B.Result);Assert.Equal(2,svm.Inputs.Count);
            var inputs=svm.Inputs.ToArray();Assert.Equal(3000,inputs[0].Forward.Length);Assert.Equal(3000,inputs[0].Reverse.Length);Assert.Equal(.01,inputs[0].Forward[0]);Assert.Equal(.02,inputs[0].Reverse[0]);
            Assert.Equal(.02,inputs[1].Forward[0]);Assert.Equal(.04,inputs[1].Reverse[0]);
            Assert.DoesNotContain("1.234",model.A.SvmText);await model.DisposeAsync();
            string normal=File.ReadAllText(model.LogFilePath);Assert.Contains("score=1.234567890123",normal);Assert.Contains("六段分界=[-2,-1,0,0.5,1]",normal);
            Assert.DoesNotContain("score=",File.ReadAllText(model.ErrorLogFilePath));return true;
        },CancellationToken.None);
    }
    [Theory]
    [InlineData(true,true,true,"OK",1280)][InlineData(false,true,true,"NG",1280)]
    [InlineData(true,false,true,"NG",1680)][InlineData(true,true,false,"NG",1680)]
    public async Task HeaderShowsCombinedVerdictAndBandWithoutScore(bool forward,bool reverse,bool passed,string expected,int width)
    {
        var ui=UiSession.Shared;using var temp=new Scratch();
        await ui.Dispatch(async()=>
        {
            string path=Path.Combine(temp.Path,"settings.json");new BenchSettingsStore(path).Save(new(){StorageRoot=temp.Path});
            await using var model=new MainWindowViewModel(path,svm:new MemorySvm());
            var pair=StationAnalysisTests.Request(temp);string image=Path.Combine(temp.Path,"image.png");ImageFile.WritePng(Frames.Frame(WorkflowContract.Original).Image,image);
            model.A.BeginCycle("current");model.A.Complete(pair.Forward with{Passed=forward,OriginalImage=image,OverlayImage=image},null,MotorDirection.Forward);
            model.A.Complete(pair.Reverse with{Passed=reverse,OriginalImage=image,OverlayImage=image},null,MotorDirection.Reverse);
            string band=passed?"高置信OK":"高置信NG";model.A.BeginSvm();Assert.True(model.A.ApplyAnalysis("current",new(passed,.123456789,band)));
            var window=new MainWindow(model){Width=width,Height=800};window.Show();model.Refresh();
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(()=>{},Avalonia.Threading.DispatcherPriority.Background);
            var root=(Control)window.Content!;root.Measure(new Size(width,800));root.Arrange(new Rect(0,0,width,800));
            var panel=window.FindControl<StationPanel>("StationA")!;Assert.Equal(expected,panel.FindControl<TextBlock>("StationRunState")!.Text);
            Assert.Equal("综合指标分类："+band,panel.FindControl<TextBlock>("StationSvmBand")!.Text);Assert.DoesNotContain("123456789",model.A.SvmText);
            string? output=Environment.GetEnvironmentVariable("JIEHE_TEST_ARTIFACTS");if(!string.IsNullOrEmpty(output)){using var bitmap=window.CaptureRenderedFrame();Assert.NotNull(bitmap);bitmap.Save(Path.Combine(output,$"svm-{expected}-{forward}-{reverse}-{passed}-{width}.png"));}
            model.A.BeginCycle("new");Assert.False(model.A.ApplyAnalysis("current",new(false,10,"高置信NG")));Assert.Equal("综合指标分类：待推理",model.A.SvmText);
            await model.DisposeAsync();window.Close();return true;
        },CancellationToken.None);
    }
}
