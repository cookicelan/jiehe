using Avalonia.Controls;
using Jiehe.Algocade.Core.Models;
using Jiehe.Algocade.Desktop;
using Jiehe.Algocade.Desktop.ViewModels;
using Jiehe.Algocade.Infrastructure.Algocade;
using Jiehe.Algocade.Infrastructure.Persistence;
using Xunit;

namespace Jiehe.Algocade.Tests;

[Collection("AvaloniaUI")]
public sealed class CaptureOnlyValidationTests
{
    [Fact] public async Task OriginalDashboardCanCaptureBothDirectionsWithoutCreatingAnyMotionConnection()
    {
        using var temp = new Scratch();
        await UiSession.Shared.Dispatch(async () =>
        {
            string path = Path.Combine(temp.Path,"settings.json");
            new BenchSettingsStore(path).Save(new(){StorageRoot=temp.Path,AutoRounds=1,IntervalSeconds=0,ForwardWaitSeconds=.05,ReverseWaitSeconds=0});
            int motionCalls = 0;
            var runtimes = new List<FakeRuntime>();
            await using var model = new MainWindowViewModel(path,(profile,settings)=>
            {
                var fake = new FakeRuntime{Profile=profile,AutoContinuous=true,ThreeSecondSvmSignal=true,FixedPrediction=true};
                runtimes.Add(fake);
                return new BenchClient(temp.Path,settings.StorageRoot,profile,transport:fake,audio:new MemoryAudio());
            },_=>{motionCalls++;throw new IOException("没有运动卡");},new MemorySvm());
            var window = new MainWindow(model){Width=1280,Height=800};
            window.Show();model.SettingsCommand.Execute(null);
            var mode = window.FindControl<CheckBox>("CaptureOnlyValidationInput")!;
            Assert.False(model.CaptureOnlyValidation);
            mode.IsChecked = true;
            Assert.True(model.CaptureOnlyValidation);
            model.PropertyChanged += (_,e)=>
            {
                if(e.PropertyName==nameof(model.Status)&&model.Status.Contains("正转采集前"))
                {model.CaptureOnlyValidation=false;Assert.True(model.CaptureOnlyValidation);}
            };
            await model.StartCollectionAsync();
            Assert.Equal(0,motionCalls);Assert.False(model.MotionConnected);Assert.False(model.AllowRealOutputs);
            Assert.Equal(4,model.Completed);Assert.Equal(2,runtimes.Count);
            Assert.All(runtimes,f=>Assert.Equal(2,f.Triggers));
            await model.DisposeAsync();window.Close();
            Assert.Single(Directory.GetFiles(Path.Combine(temp.Path,"采集"),"推理结果.xlsx",SearchOption.AllDirectories));
            return true;
        },CancellationToken.None);
    }
}
