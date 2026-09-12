using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using BRCDAQdemo.Avalonia;
using BRCDAQdemo.Avalonia.Controls;
using BRCDAQdemo.Avalonia.Views;
using BRCDAQdemo.Core.ViewModels;
using ScottPlot.Plottables;

if (!args.Contains("--offline")) throw new Exception("UI verification must use --offline.");
AppBuilder.Configure<App>().UsePlatformDetect().WithInterFont()
    .AfterSetup(_ => Dispatcher.UIThread.Post(Run))
    .StartWithClassicDesktopLifetime(args);

static async void Run()
{
    string output = Path.Combine(Environment.CurrentDirectory, "build", "ui_v54");
    Directory.CreateDirectory(output);
    var report = new List<string>();
    void Check(bool value, string message)
    {
        if (!value) throw new Exception(message);
        report.Add("PASS: " + message);
    }
    try
    {
        await Task.Delay(1000);
        var desktop = (IClassicDesktopStyleApplicationLifetime)Application.Current!.ApplicationLifetime!;
        var window = (ScopeWindow)desktop.MainWindow!;
        var forward = window.FindControl<AvaPlot>("WavePlot")!;
        var reverse = window.FindControl<AvaPlot>("ReverseWavePlot")!;
        var vm = (ScopeWindowViewModel)window.DataContext!;
        vm.StatusMessage = "采集、复位和分析完成";
        vm.NgZeroMissInferenceResultText = "NG";
        vm.NgZeroMissInferenceScoreText = "2.3919";
        vm.NgZeroMissInferenceThresholdText = "6_高置信NG";
        vm.DetrResultText = "NG";
        vm.DetrForwardText = "NG";
        vm.DetrReverseText = "OK";
        string images = Path.Combine(Environment.CurrentDirectory, "build", "detr_parity_v53b", "cuda_0", "DETR_R101");
        vm.DetrForwardImagePath = Directory.GetFiles(images, "detection.png", SearchOption.AllDirectories).First(p => Path.GetFileName(Path.GetDirectoryName(p))!.StartsWith("NG_"));
        vm.DetrReverseImagePath = Directory.GetFiles(images, "detection.png", SearchOption.AllDirectories).First(p => Path.GetFileName(Path.GetDirectoryName(p))!.StartsWith("OK_"));
        var channels = new List<ScopeWindowViewModel.ChannelProperty>
        {
            new() { Id = 1, ShowSignal = true, IsEnabled = true, SensitivityMvPerUnit = 100 }
        };
        async Task Frame(MotorDirection direction, int count, double amplitude)
        {
            double[] data = Enumerable.Range(0, count).Select(i => amplitude * Math.Sin(i * 0.04) * (0.6 + 0.4 * Math.Sin(i * 0.0001))).ToArray();
            await window.Render(new AcquisitionBlock(channels, data, 51200, true, direction));
            var plot = direction == MotorDirection.Forward ? forward : reverse;
            var signal = (Signal)plot.Plot.PlottableList.Single();
            Check(signal.GetAxisLimits().Right <= count / 51200d + 0.002, "progressive trace does not fill unacquired time");
        }
        async Task Snapshot(string name, int width, int height)
        {
            window.Width = width;
            window.Height = height;
            await Task.Delay(400);
            var content = (Control)window.Content!;
            content.Measure(new Size(width, height));
            content.Arrange(new Rect(0, 0, width, height));
            using var bitmap = new RenderTargetBitmap(new PixelSize(width, height), new Vector(96, 96));
            bitmap.Render(window);
            bitmap.Save(Path.Combine(output, name + ".png"));
        }
        await window.ClearWaveformsAsync();
        Check(forward.Plot.PlottableList.Count == 0 && reverse.Plot.PlottableList.Count == 0, "both plots clear before new capture");
        for (int n = 25600; n <= 153600; n += 25600) await Frame(MotorDirection.Forward, n, 0.2);
        var retained = forward.Plot.PlottableList.Single();
        await Frame(MotorDirection.Reverse, 51200, 0.1);
        await Snapshot("reverse_progress", 1600, 900);
        for (int n = 76800; n <= 153600; n += 25600) await Frame(MotorDirection.Reverse, n, 0.1);
        Check(ReferenceEquals(retained, forward.Plot.PlottableList.Single()), "reverse frames never overwrite frozen forward trace");
        await Snapshot("completed_1600", 1600, 900);
        await Snapshot("completed_1360", 1360, 720);
        Check(forward.Bounds.Height > 80 && reverse.Bounds.Height > 80, "both waveforms remain visible at minimum window size");
        await window.ClearWaveformsAsync();
        Check(forward.Plot.PlottableList.Count == 0 && reverse.Plot.PlottableList.Count == 0, "next capture clears both frozen traces");
        await Snapshot("cleared", 1360, 720);
        report.Add("ALL CHECKS PASSED");
        File.WriteAllLines(Path.Combine(output, "checks.txt"), report);
        vm.Dispose();
        Environment.Exit(0);
    }
    catch (Exception ex)
    {
        report.Add(ex.ToString());
        File.WriteAllLines(Path.Combine(output, "checks.txt"), report);
        Environment.Exit(1);
    }
}
