using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BRCDAQdemo.Avalonia;
using BRCDAQdemo.Avalonia.Controls;
using BRCDAQdemo.Avalonia.Views;
using BRCDAQdemo.Core.ViewModels;

if (!args.Contains("--offline")) throw new Exception("Offline test only");
AppBuilder.Configure<App>().UsePlatformDetect().WithInterFont()
    .AfterSetup(_ => Dispatcher.UIThread.Post(Run)).StartWithClassicDesktopLifetime(args);
static async void Run()
{
    string output = Path.Combine(Environment.CurrentDirectory, "build", "live_audio_v63", "ui");
    Directory.CreateDirectory(output);
    var report = new List<string>();
    void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
        report.Add("PASS: " + message);
    }
    try
    {
        await Task.Delay(700);
        var desktop = (IClassicDesktopStyleApplicationLifetime)Application.Current!.ApplicationLifetime!;
        var window = (ScopeWindow)desktop.MainWindow!;
        var vm = (ScopeWindowViewModel)window.DataContext!;
        var checkbox = window.GetVisualDescendants().OfType<CheckBox>().Single(c => Equals(c.Content, "采集时实时听音（ch1）"));
        var volume = window.GetVisualDescendants().OfType<Slider>().Single();
        Check(checkbox.IsChecked == true && volume.Value == 30, "listening defaults on with 30% volume");
        checkbox.IsChecked = false;
        Check(!vm.LiveListeningEnabled, "checkbox updates view model");
        checkbox.IsChecked = true;
        volume.Value = 45;
        Check(vm.LiveListeningVolume == 45, "volume slider updates monitor setting");
        vm.Started = true;
        Check(!checkbox.IsEnabled && volume.IsEnabled, "capture locks mode while volume remains adjustable");
        vm.Started = false;
        Check(checkbox.IsEnabled, "next capture can change listening mode");
        vm.LiveListeningVolume = 30;
        vm.LiveListeningStatus = "待采集（静音）";
        foreach (var size in new[] { new Size(1600, 900), new Size(1360, 720) })
        {
            window.Width = size.Width; window.Height = size.Height;
            await Task.Delay(300);
            var content = (Control)window.Content!;
            content.Measure(size); content.Arrange(new Rect(size));
            using var bitmap = new RenderTargetBitmap(new PixelSize((int)size.Width, (int)size.Height), new Vector(96, 96));
            bitmap.Render(window);
            bitmap.Save(Path.Combine(output, $"listening_{size.Width:0}.png"));
            Check(window.FindControl<AvaPlot>("WavePlot")!.Bounds.Height > 80
                && window.FindControl<AvaPlot>("ReverseWavePlot")!.Bounds.Height > 80,
                $"both waveforms remain visible at {size.Width}x{size.Height}");
        }
        report.Add("ALL LIVE AUDIO UI CHECKS PASSED");
        File.WriteAllLines(Path.Combine(output, "checks.txt"), report);
        vm.Dispose(); Environment.Exit(0);
    }
    catch (Exception ex)
    {
        report.Add(ex.ToString()); File.WriteAllLines(Path.Combine(output, "checks.txt"), report);
        Environment.Exit(1);
    }
}
