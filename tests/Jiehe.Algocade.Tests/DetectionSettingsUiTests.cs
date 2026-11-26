using Avalonia.Controls;
using Avalonia.Headless;
using Algocade.Workflow.Protocol;
using Jiehe.Algocade.Core.Models;
using Jiehe.Algocade.Desktop;
using Jiehe.Algocade.Desktop.ViewModels;
using Jiehe.Algocade.Infrastructure.Persistence;
using Xunit;

namespace Jiehe.Algocade.Tests;

[Collection("AvaloniaUI")]
public sealed class DetectionSettingsUiTests
{
    [Fact] public async Task SettingsAreVisibleEditableAndSavedAndSummaryExplainsActualVerdict()
    {
        using var temp=new Scratch(); await UiSession.Shared.Dispatch(async()=>
        {
            string path=Path.Combine(temp.Path,"settings.json");new BenchSettingsStore(path).Save(new(){StorageRoot=temp.Path});
            await using var vm=new MainWindowViewModel(path,svm:new MemorySvm()); var window=new MainWindow(vm){Width=1400,Height=900}; window.Show();
            try
            {
                vm.SettingsCommand.Execute(null);
                Assert.True(window.FindControl<StackPanel>("DetectionSettingsPanel")!.IsEffectivelyVisible);
                Assert.True(window.FindControl<CheckBox>("DetectionEnabledInput")!.IsChecked);
                Assert.Null(window.FindControl<NumericUpDown>("DetectionMaxWidthInput")!.Value);
                window.FindControl<NumericUpDown>("DetectionWidthInput")!.Value=25m;
                window.FindControl<NumericUpDown>("DetectionLengthInput")!.Value=100m;
                window.FindControl<NumericUpDown>("DetectionAreaInput")!.Value=1200m;
                window.FindControl<NumericUpDown>("DetectionNgCountInput")!.Value=3m;
                window.FindControl<NumericUpDown>("DetectionMaxWidthInput")!.Value=80m;
                window.FindControl<NumericUpDown>("DetectionMaxLengthInput")!.Value=200m;
                window.FindControl<NumericUpDown>("DetectionMaxAreaInput")!.Value=10000m;
                vm.SaveSettingsCommand.Execute(null); var saved=new BenchSettingsStore(path).Load().Detection;
                Assert.Equal(25,saved.WidthPixels);Assert.Equal(100,saved.LengthPixels);Assert.Equal(1200,saved.AreaPixels);Assert.Equal(3,saved.NgBoxCount);
                Assert.Equal(80,saved.MaxWidthPixels);Assert.Equal(200,saved.MaxLengthPixels);Assert.Equal(10000,saved.MaxAreaPixels);
                Assert.Null(window.FindControl<Control>("DetectionVersionInput"));Assert.Null(window.FindControl<Control>("DetectionEventGapInput"));
                string? output=Environment.GetEnvironmentVariable("JIEHE_TEST_ARTIFACTS");
                if(!string.IsNullOrEmpty(output)){using var screenshot=window.CaptureRenderedFrame();screenshot!.Save(Path.Combine(output,"detection-parameters.png"));}
                window.FindControl<NumericUpDown>("DetectionMaxWidthInput")!.Value=null;
                vm.SaveSettingsCommand.Execute(null);Assert.Null(new BenchSettingsStore(path).Load().Detection.MaxWidthPixels);
            }
            finally {window.Close();}return true;
        },CancellationToken.None);
    }
    [Fact] public async Task AbCycleUsesCurrentUiRulesEvenForAnAlreadyConnectedIdleClient()
    {
        using var temp=new Scratch(); await UiSession.Shared.Dispatch(async()=>
        {
            string path=Path.Combine(temp.Path,"settings.json");new BenchSettingsStore(path).Save(new(){StorageRoot=temp.Path,AutoRounds=1,IntervalSeconds=0,ReverseWaitSeconds=0});
            var runtimes=new List<FakeRuntime>();
            await using var vm=new MainWindowViewModel(path,(old,settings)=>
            {
                var p=WorkflowProfile.CurrentDetectionExport(old.Station);var fake=new FakeRuntime{Profile=p,AutoContinuous=true,ThreeSecondSvmSignal=true};runtimes.Add(fake);
                fake.CaptureFrameFactory=(endpoint,scope)=>
                {
                    if(endpoint==p.Original)return DetectionArchiveTests.Original(p,scope);
                    if(endpoint!=p.BoxOutput!.EndpointId)return Frames.Frame(endpoint,scope);
                    string text=p.Station==StationId.A ? (scope=="scope-1"?"[[[10,0],[12,100],0]]":"[[[1,0],[90,100],0]]")
                        : (scope=="scope-1"?"[[[10,0],[12,100],0],[[60,0],[62,100],0]]":"[]");
                    return new DataUpdate{RunId="run-1",EndpointId=endpoint,GenerationId=scope+endpoint,Sequence=1,Mode=UpdateMode.Append,AppendKind=AppendKind.Items,
                        Scope=new(){Id=scope,Kind="capture",Starts=true,Ends=true},Scalar=new(){Text=text}};
                };
                return new BenchClient(temp.Path,temp.Path,p,transport:fake,audio:new MemoryAudio());
            },svm:new MemorySvm());
            vm.CaptureOnlyValidation=true;await vm.InitializeAsync(); // This client was created before the user edits parameters.
            vm.DetectionLength=50;await vm.StartCollectionAsync().WaitAsync(TimeSpan.FromSeconds(15));
            await CoordinatorTests.Wait(()=>{vm.Refresh();return vm.A.Result=="OK"&&vm.B.Result=="NG";});
            Assert.Equal(4,vm.Completed); Assert.Equal(2,runtimes.Count);
            Assert.Contains("NG框 1",vm.A.Forward.DetectionSummary); Assert.Contains("二次判定 OK",vm.A.Forward.DetectionSummary);
            Assert.Contains("NG框 1",vm.A.Reverse.DetectionSummary); Assert.Contains("NG框 2",vm.B.Forward.DetectionSummary);
            Assert.Contains("像素",vm.B.Forward.DetectionDetails);Assert.Contains("面积",vm.B.Forward.DetectionDetails);
            string[] jsons=Directory.GetFiles(Path.Combine(temp.Path,"采集"),"*.json",SearchOption.AllDirectories).Where(p=>!new[]{"capture.json","timing.json","inspection.json"}.Contains(Path.GetFileName(p))).ToArray();
            Assert.Equal(4,jsons.Length);
            foreach(var file in jsons){using var json=System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(file));Assert.True(json.RootElement.GetProperty("detection").GetProperty("secondaryApplied").GetBoolean());Assert.Equal(50,json.RootElement.GetProperty("rules").GetProperty("lengthPixels").GetDouble());}
            string? artifacts=Environment.GetEnvironmentVariable("JIEHE_TEST_ARTIFACTS");
            if(!string.IsNullOrEmpty(artifacts))
            {
                var screen=new MainWindow(vm){Width=1400,Height=900};screen.Show();vm.Refresh();
                using var screenshot=screen.CaptureRenderedFrame();screenshot!.Save(Path.Combine(artifacts,"detection-results.png"));screen.Close();
            }
            return true;
        },CancellationToken.None);
    }
}
