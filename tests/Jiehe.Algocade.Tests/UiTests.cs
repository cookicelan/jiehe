using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.VisualTree;
using Jiehe.Algocade.Core.Models;
using Jiehe.Algocade.Desktop;
using Jiehe.Algocade.Desktop.Composition;
using Jiehe.Algocade.Desktop.ViewModels;
using Jiehe.Algocade.Desktop.Views;
using Jiehe.Algocade.Infrastructure.Persistence;
using Xunit;

namespace Jiehe.Algocade.Tests;

public static class TestApplication
{
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>().UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
}
public sealed class UiTests
{
    [Fact] public async Task ClosingDuringManualCaptureCancelsCycleAndMutesBeforeDisposingServices()
    {
        using var ui = HeadlessUnitTestSession.StartNew(typeof(TestApplication)); using var temp = new Scratch();
        await ui.Dispatch(async () =>
        {
            var settingsPath = Path.Combine(temp.Path, "settings.json"); new SettingsStore(settingsPath).Save(new AppSettings { StorageRoot = temp.Path });
            var acquisition = new MemoryAcquisition { AutoSamples = false }; var audio = new MemoryAudio();
            var services = new DashboardServices(settingsPath, acquisition, audio, new MemorySvm()); var model = new MainWindowViewModel(services);
            await model.ConnectAsync(); var cycle = model.RunManualAsync(StationId.A);
            await CoordinatorTests.Wait(() => acquisition.Triggers == 1);
            await model.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3));
            await Assert.ThrowsAnyAsync<Exception>(() => cycle);
            Assert.Null(audio.SelectedStation); Assert.False(acquisition.IsReady);
        }, CancellationToken.None);
    }
    [Fact] public async Task IndustrialDashboardBindsTwoStationsAndShowsEquipmentHealthWithoutFakeConnection()
    {
        using var ui = HeadlessUnitTestSession.StartNew(typeof(TestApplication));
        using var temp = new Scratch();
        await ui.Dispatch(async () =>
        {
            var settingsPath = Path.Combine(temp.Path, "settings.json");
            new SettingsStore(settingsPath).Save(new AppSettings { StorageRoot = temp.Path });
            var services = new DashboardServices(settingsPath, new MemoryAcquisition(), new MemoryAudio(), new MemorySvm());
            var model = new MainWindowViewModel(services);
            var window = new MainWindow(model); window.Show(); model.Refresh();
            Assert.Equal("A 工位 / CH1", model.A.Title); Assert.Equal("B 工位 / CH2", model.B.Title);
            Assert.Equal(2, window.GetVisualDescendants().OfType<StationPanel>().Count());
            Assert.Equal(4, window.GetVisualDescendants().OfType<DirectionPanel>().Count());
            Assert.Equal("未连接", model.CardStatus); Assert.Equal("当前静音", model.Listening); Assert.Equal(0, model.Total);
            Assert.False(model.ManualACommand.CanExecute(null)); Assert.False(services.Plc.IsConnected);
            var labels = window.GetVisualDescendants().OfType<TextBlock>().Select(x => x.Text).ToArray();
            Assert.Contains("运行日志", labels); Assert.Contains("今日统计", labels); Assert.DoesNotContain("今日记录", labels);
            model.SettingsCommand.Execute(null); Assert.True(model.SettingsVisible); Assert.False(model.IsHome);
            model.HomeCommand.Execute(null); Assert.True(model.IsHome);
            var output = Environment.GetEnvironmentVariable("JIEHE_TEST_ARTIFACTS");
            if (!string.IsNullOrEmpty(output))
            {
                Directory.CreateDirectory(output);
                using var frame = window.CaptureRenderedFrame(); Assert.NotNull(frame); frame.Save(Path.Combine(output, "dashboard-empty.png"));
            }
            await model.DisposeAsync(); window.Close();
        }, CancellationToken.None);
    }
    [Fact] public async Task ManualAcquisitionUpdatesBoundImagesAndReturnsBeforeOtherStationsAnalysis()
    {
        using var ui = HeadlessUnitTestSession.StartNew(typeof(TestApplication)); using var temp = new Scratch();
        await ui.Dispatch(async () =>
        {
            var settingsPath = Path.Combine(temp.Path, "settings.json");
            new SettingsStore(settingsPath).Save(new AppSettings { StorageRoot = temp.Path, Production = new("01线", "A系列", "JH001", true, 0) });
            var acquisition = new MemoryAcquisition();
            var services = new DashboardServices(settingsPath, acquisition, new MemoryAudio(), new MemorySvm());
            var model = new MainWindowViewModel(services); var window = new MainWindow(model); window.Show();
            await model.ConnectAsync(); await model.RunManualAsync(StationId.B);
            var image = Spectrogram(); acquisition.EmitImages(StationId.B, "scope-1", image: image); acquisition.EmitImages(StationId.B, "scope-2", image: image);
            acquisition.EmitContinuous(StationId.A); acquisition.EmitContinuous(StationId.B);
            model.Refresh(); Assert.NotNull(model.B.Forward.Image); Assert.NotNull(model.B.Reverse.Image);
            Assert.Equal("在线 · CH1/CH2 数据正常", model.CardStatus); Assert.Equal("当前静音", model.Listening);
            Assert.True(model.ManualACommand.CanExecute(null));
            var output = Environment.GetEnvironmentVariable("JIEHE_TEST_ARTIFACTS");
            if (!string.IsNullOrEmpty(output))
            {
                Directory.CreateDirectory(output);
                using var frame = window.CaptureRenderedFrame(); Assert.NotNull(frame); frame.Save(Path.Combine(output, "dashboard-fixture.png"));
            }
            await model.DisposeAsync(); window.Close();
        }, CancellationToken.None);
    }
    private static ImageFrame Spectrogram()
    {
        const int width = 601, height = 256; var pixels = new byte[width * height * 4];
        for (int y = 0; y < height; y++) for (int x = 0; x < width; x++)
        {
            var intensity = Math.Clamp(Math.Sin(y * .14) * .25 + Math.Sin(x * .04) * .1 + (double)y / height * .5, 0, 1);
            int offset = (y * width + x) * 4; pixels[offset] = (byte)(intensity * 255); pixels[offset + 1] = (byte)(intensity * 220); pixels[offset + 2] = (byte)(180 - intensity * 130); pixels[offset + 3] = 255;
        }
        return new(width, height, width * 4, "Rgba32", pixels);
    }
}
