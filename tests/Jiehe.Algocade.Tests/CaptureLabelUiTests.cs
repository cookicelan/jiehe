using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Jiehe.Algocade.Core.Models;
using Jiehe.Algocade.Desktop;
using Jiehe.Algocade.Desktop.ViewModels;
using Jiehe.Algocade.Infrastructure.Algocade;
using Jiehe.Algocade.Infrastructure.Persistence;
using Xunit;

namespace Jiehe.Algocade.Tests;

[Collection("AvaloniaUI")]
public sealed class CaptureLabelUiTests
{
    private static string Settings(Scratch temp)
    {
        string path=Path.Combine(temp.Path,"settings.json");new BenchSettingsStore(path).Save(new(){StorageRoot=temp.Path,IntervalSeconds=0,
            Motion=new(){Enabled=true,CylinderTimeoutSeconds=.5,FixtureSettleSeconds=0,SpinupSeconds=0}});return path;
    }
    [Theory][InlineData(0,"异音","已知异音")][InlineData(1,"000000123","000000456")][InlineData(2,"700","800")][InlineData(3,"B81","B82")]
    public async Task EachCatalogCanAddRenameDeleteAndPersist(int index,string added,string renamed)
    {
        using var temp=new Scratch();var ui=UiSession.Shared;
        await ui.Dispatch(async()=>
        {
            string path=Settings(temp);
            await using(var model=new MainWindowViewModel(path))
            {
                var catalog=model.LabelCatalogs[index];catalog.NewValue=added;catalog.AddCommand.Execute(null);
                Assert.Contains(added,catalog.Options);Assert.Equal(added,catalog.Selected);
                catalog.NewValue=renamed;catalog.RenameCommand.Execute(null);Assert.DoesNotContain(added,catalog.Options);Assert.Equal(renamed,catalog.Selected);
            }
            await using(var reopened=new MainWindowViewModel(path))
            {
                var catalog=reopened.LabelCatalogs[index];Assert.Contains(renamed,catalog.Options);Assert.Equal(renamed,catalog.Selected);
                catalog.DeleteCommand.Execute(null);Assert.DoesNotContain(renamed,catalog.Options);Assert.NotEmpty(catalog.Options);
            }
            await using var final=new MainWindowViewModel(path);Assert.DoesNotContain(renamed,final.LabelCatalogs[index].Options);return true;
        },CancellationToken.None);
    }
    [Fact] public async Task LastOptionDuplicateAndInvalidNameAreRejectedWithoutChangingSavedCatalog()
    {
        using var temp=new Scratch();var ui=UiSession.Shared;
        await ui.Dispatch(async()=>
        {
            string path=Settings(temp);await using var model=new MainWindowViewModel(path);var catalog=model.LabelCatalogs[1];byte[] before=File.ReadAllBytes(path);
            catalog.DeleteCommand.Execute(null);Assert.Contains("至少保留",model.Status);Assert.Single(catalog.Options);
            catalog.NewValue=model.MotorModel;catalog.AddCommand.Execute(null);Assert.Contains("已存在",model.Status);
            catalog.NewValue="../bad";catalog.RenameCommand.Execute(null);Assert.Contains("非法字符",model.Status);
            Assert.Equal(before,File.ReadAllBytes(path));return true;
        },CancellationToken.None);
    }
    [Fact] public async Task RemovingDefaultQualityDoesNotReappearAfterRestart()
    {
        using var temp=new Scratch();var ui=UiSession.Shared;
        await ui.Dispatch(async()=>
        {
            string path=Settings(temp);
            await using(var model=new MainWindowViewModel(path)){model.LabelCatalogs[0].DeleteCommand.Execute(null);Assert.Equal("NG",model.QualityLabel);}
            await using var reopened=new MainWindowViewModel(path);Assert.Equal(new[]{"NG"},reopened.QualityLabels);return true;
        },CancellationToken.None);
    }
    [Fact] public async Task FailedSettingsWriteRollsBackCatalogAndSelection()
    {
        using var temp=new Scratch();var ui=UiSession.Shared;
        await ui.Dispatch(async()=>
        {
            string path=Settings(temp);await using var model=new MainWindowViewModel(path);
            File.Delete(path);Directory.CreateDirectory(path);
            var catalog=model.LabelCatalogs[1];catalog.NewValue="000000456";catalog.AddCommand.Execute(null);
            Assert.Equal(new[]{"01060732001"},catalog.Options);Assert.Equal("01060732001",model.MotorModel);Assert.StartsWith("异常：",model.Status);
            return true;
        },CancellationToken.None);
    }
    [Fact] public async Task ModelDropdownArrowOpensChoicesAndSelectionUpdatesMainLabel()
    {
        using var temp=new Scratch();var ui=UiSession.Shared;
        await ui.Dispatch(async()=>
        {
            await using var model=new MainWindowViewModel(Settings(temp));var catalog=model.LabelCatalogs[1];
            catalog.NewValue="000000456";catalog.AddCommand.Execute(null);model.MotorModel="01060732001";
            var window=new MainWindow(model){Width=1280,Height=800};window.Show();
            using(var frame=window.CaptureRenderedFrame()){}
            window.FindControl<Button>("MotorModelChoices")!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            var selector=window.FindControl<AutoCompleteBox>("MotorModelSelector")!;
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(()=>{},Avalonia.Threading.DispatcherPriority.Background);
            Assert.True(selector.IsDropDownOpen);selector.SelectedItem="000000456";
            window.KeyPress(Key.Enter,RawInputModifiers.None,PhysicalKey.Enter,"\r");
            window.KeyRelease(Key.Enter,RawInputModifiers.None,PhysicalKey.Enter,"\r");
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(()=>{},Avalonia.Threading.DispatcherPriority.Background);
            Assert.Equal("000000456",selector.Text);Assert.Equal("000000456",model.MotorModel);
            await model.DisposeAsync();window.Close();return true;
        },CancellationToken.None);
    }
    [Fact] public async Task AutomaticPairUsesManualQualityAndSharedTimestampForBothDirections()
    {
        using var temp=new Scratch();var ui=UiSession.Shared;
        await ui.Dispatch(async()=>
        {
            using var card=new SimulatedMotion();await using var model=new MainWindowViewModel(Settings(temp),(p,s)=>new BenchClient(temp.Path,s.StorageRoot,p,
                transport:new FakeRuntime{Profile=p,AutoContinuous=true,ThreeSecondSvmSignal=true,FixedPrediction=true},audio:new MemoryAudio()),_=>card,
                new MemorySvm{Hook=_=>Task.FromResult(new SvmResult(true,-3,"高置信OK"))});
            model.QualityLabel="NG";model.MotorModel="000000123";model.AutoRounds=1;await model.StartCollectionAsync();
            await CoordinatorTests.Wait(()=>{model.Refresh();return model.A.Result=="OK"&&model.B.Result=="OK";});
            foreach(string station in new[]{"A工位","B工位"})
            {
                string stationDirectory=Assert.Single(Directory.GetDirectories(Path.Combine(temp.Path,"采集"),station,SearchOption.AllDirectories));
                string[] dirs=Directory.GetDirectories(stationDirectory);Assert.Equal(2,dirs.Length);
                var names=dirs.Select(Path.GetFileName).ToArray();Assert.All(names,n=>Assert.StartsWith("NG_000000123_600_A75_",n));
                Assert.Equal(names.Single(n=>n!.EndsWith("_正转"))![..^3],names.Single(n=>n!.EndsWith("_反转"))![..^3]);
                Assert.All(dirs,d=>Assert.True(File.Exists(Path.Combine(d,Path.GetFileName(d)+".tdms"))));
            }
            return true;
        },CancellationToken.None);
    }
    [Fact] public async Task LabelSelectionAndCatalogEditsAreLockedDuringAutomaticTest()
    {
        using var temp=new Scratch();var ui=UiSession.Shared;
        await ui.Dispatch(async()=>
        {
            using var card=new SimulatedMotion();await using var model=new MainWindowViewModel(Settings(temp),(p,s)=>new BenchClient(temp.Path,s.StorageRoot,p,
                transport:new FakeRuntime{Profile=p,AutoContinuous=true,AutoContinuousSlope=4},audio:new MemoryAudio()),_=>card);
            Task run=model.StartCollectionAsync();await CoordinatorTests.Wait(()=>{model.Refresh();return model.A.RunStage==StationRunStage.Stabilizing;});
            model.QualityLabel="NG";model.MotorModel="new";var catalog=model.LabelCatalogs[3];catalog.NewValue="B82";catalog.AddCommand.Execute(null);
            Assert.Equal("OK",model.QualityLabel);Assert.Equal("01060732001",model.MotorModel);Assert.DoesNotContain("B82",catalog.Options);Assert.False(catalog.AddCommand.CanExecute(null));
            model.StopCommand.Execute(null);await run;await model.StopCompletion;return true;
        },CancellationToken.None);
    }
    [Theory][InlineData(1280,800)][InlineData(1680,1000)]
    public async Task DashboardShowsFourSelectorsAndSettingsShowsCatalogEditors(int width,int height)
    {
        using var temp=new Scratch();var ui=UiSession.Shared;
        await ui.Dispatch(async()=>
        {
            await using var model=new MainWindowViewModel(Settings(temp));var window=new MainWindow(model){Width=width,Height=height};window.Show();
            window.Measure(new Size(width,height));window.Arrange(new Rect(0,0,width,height));
            var selectors=window.FindControl<StackPanel>("CaptureLabelSelectors")!;Assert.True(selectors.IsVisible);
            Assert.Equal("01060732001",window.FindControl<AutoCompleteBox>("MotorModelSelector")!.Text);
            Assert.Equal("OK",window.FindControl<ComboBox>("QualityLabelSelector")!.SelectedItem);
            var selectorCorner=selectors.TranslatePoint(new Point(selectors.Bounds.Width,0),window)!.Value;Assert.True(selectorCorner.X<=width,$"标签控件超出窗口：{selectorCorner.X}");
            string? output=Environment.GetEnvironmentVariable("JIEHE_TEST_ARTIFACTS");
            if(!string.IsNullOrEmpty(output)){using var frame=window.CaptureRenderedFrame();frame!.Save(Path.Combine(output,$"capture-labels-{width}.png"));}
            model.SettingsCommand.Execute(null);Assert.False(selectors.IsVisible);Assert.Equal(4,window.FindControl<ItemsControl>("LabelCatalogEditors")!.ItemCount);
            if(!string.IsNullOrEmpty(output)){using var frame=window.CaptureRenderedFrame();frame!.Save(Path.Combine(output,$"label-catalogs-{width}.png"));}
            await model.DisposeAsync();window.Close();return true;
        },CancellationToken.None);
    }
}
