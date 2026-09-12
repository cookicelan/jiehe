using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using BRCDAQdemo.Core;
using BRCDAQdemo.Core.ViewModels;
using ScottPlot;
using ScottPlot.DataSources;
using ScottPlot.Plottables;
using System;
using System.Collections.Specialized;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace BRCDAQdemo.Avalonia.Views;

public partial class ScopeWindow : Window, IDirectionalWaveformRenderer
{
    private static readonly ScottPlot.Palettes.Category10 Palette = new();
    private const int MaxDisplayPointsPerChannel = 20000;
    private const double FixedWaveformDurationSeconds = 3;
    private readonly SemaphoreSlim _renderLock = new(1, 1);
    private readonly ScopeWindowViewModel _viewModel;
    private readonly CancellationTokenSource _windowCts = new();
    private bool _autoY = true;
    private bool _closing;
    private int _exitStarted;
    private readonly HashSet<Key> _pressedShortcutKeys = new();
    private bool _startShortcutArmed = true;

    public ScopeWindow()
    {
        InitializeComponent();
        ApplyDarkTheme();
        ConfigurePlotMenu();
        UpdateAxisTextBoxes();

        _viewModel = new ScopeWindowViewModel
        {
            Renderer = this,
            FileWriter = new MinimalTdmsWriter()
        };
        DataContext = _viewModel;
        _viewModel.Logs.CollectionChanged += Logs_CollectionChanged;
        Opened += ScopeWindow_Opened;
        KeyDown += ScopeWindow_KeyDown;
        KeyUp += ScopeWindow_KeyUp;
    }

    private void ScopeWindow_Opened(object? sender, EventArgs e)
    {
        _ = StartStartupTasksAsync();
    }

    private async Task StartStartupTasksAsync()
    {
        try
        {
            if (Environment.GetCommandLineArgs().Contains("--offline"))
            {
                await _viewModel.PreloadInferenceServiceAsync();
                return;
            }
            await Task.WhenAll(
                _viewModel.AutoConnectHardwareAndEnableLiveOutputAsync(),
                _viewModel.PreloadInferenceServiceAsync());
        }
        catch
        {
        }
    }

    private async void ScopeWindow_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.KeyModifiers != KeyModifiers.Control)
            return;

        if (e.Key != Key.J && e.Key != Key.K && e.Key != Key.L)
            return;

        e.Handled = true;
        _pressedShortcutKeys.Add(e.Key);
        if (!_startShortcutArmed)
            return;

        if (!_pressedShortcutKeys.Contains(Key.J) || !_pressedShortcutKeys.Contains(Key.K) || !_pressedShortcutKeys.Contains(Key.L))
            return;

        _startShortcutArmed = false;
        await _viewModel.StartFromShortcutAsync();
    }

    private void ScopeWindow_KeyUp(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.J || e.Key == Key.K || e.Key == Key.L)
            _pressedShortcutKeys.Remove(e.Key);

        if (e.Key == Key.LeftCtrl || e.Key == Key.RightCtrl || _pressedShortcutKeys.Count == 0)
            _startShortcutArmed = true;
    }

    private void ApplyDarkTheme()
    {
        foreach (var plot in new[] { WavePlot, ReverseWavePlot })
        {
            plot.Plot.FigureBackground.Color = new Color("#1c1c1e");
            plot.Plot.Axes.Color(new Color("#888888"));
            plot.Plot.Grid.XAxisStyle.FillColor1 = new Color("#888888").WithAlpha(10);
            plot.Plot.Grid.YAxisStyle.FillColor1 = new Color("#888888").WithAlpha(10);
            plot.Plot.Grid.XAxisStyle.MajorLineStyle.Color = Colors.White.WithAlpha(15);
            plot.Plot.Grid.YAxisStyle.MajorLineStyle.Color = Colors.White.WithAlpha(15);
            plot.Plot.Grid.XAxisStyle.MinorLineStyle.Color = Colors.White.WithAlpha(5);
            plot.Plot.Grid.YAxisStyle.MinorLineStyle.Color = Colors.White.WithAlpha(5);
            plot.Plot.Grid.XAxisStyle.MinorLineStyle.Width = 1;
            plot.Plot.Grid.YAxisStyle.MinorLineStyle.Width = 1;
            plot.Plot.Axes.Margins(0, 0);
            plot.Plot.Axes.SetLimitsX(0, FixedWaveformDurationSeconds);
        }
        WavePlot.PointerReleased += WavePlot_PointerReleased;
        WavePlot.DoubleTapped += WavePlot_DoubleTapped;
    }

    private void ConfigurePlotMenu()
    {
        var menu = new ContextMenu();
        var autoY = new MenuItem { Header = "自动Y轴" };
        autoY.Click += AutoYAxis_Click;
        menu.Items.Add(autoY);
        WavePlot.ContextMenu = menu;
        var reverseMenu = new ContextMenu();
        var reverseAutoY = new MenuItem { Header = "自动Y轴" };
        reverseAutoY.Click += AutoYAxis_Click;
        reverseMenu.Items.Add(reverseAutoY);
        ReverseWavePlot.ContextMenu = reverseMenu;
        ReverseWavePlot.PointerReleased += ReverseWavePlot_PointerReleased;
    }

    public async Task Render(AcquisitionBlock block)
    {
        using var diagnosticTiming = AcquisitionDiagnostics.Measure("ui.waveform.update", "direction=" + block.Direction);
        if (_closing || block.ChannelProperties.Count == 0 || block.Points.Length < block.ChannelProperties.Count)
            return;

        await _renderLock.WaitAsync();
        try
        {
            if (_closing)
                return;

            var signalList = new List<(LegendItem LegendItem, Signal Signal)>();
            int channelCount = block.ChannelProperties.Count;
            int pointCountPerChannel = block.Points.Length / channelCount;

            for (int i = 0; i < channelCount; i++)
            {
                var channel = block.ChannelProperties[i];
                if (!channel.ShowSignal)
                    continue;

                double sensitivity = channel.SensitivityMvPerUnit <= 0 ? 1 : channel.SensitivityMvPerUnit;
                int step = Math.Max(1, pointCountPerChannel / MaxDisplayPointsPerChannel);
                double[] data = CreateDisplayData(block.Points.Slice(i * pointCountPerChannel, pointCountPerChannel), step, sensitivity, block.ValuesAreScaled);

                var adapter = new MemoryReadOnlyListAdapter<double>(data);
                var signal = new Signal(new SignalSourceDouble(adapter, step / block.SampleRate));
                signal.LineStyle.Color = Palette.GetColor(i);
                signal.MarkerStyle.IsVisible = false;

                var legendItem = new LegendItem();
                legendItem.LineStyle.Color = signal.LineStyle.Color;
                legendItem.LineStyle.Width = 2;
                legendItem.MarkerStyle.IsVisible = false;
                legendItem.LabelText = "ch" + channel.Id + "  p-p: " + (data.Max() - data.Min()).ToString("0.###", CultureInfo.InvariantCulture) + "g  ave: " + data.Average().ToString("0.###", CultureInfo.InvariantCulture) + "g";
                signalList.Add((legendItem, signal));
            }

            if (signalList.Count == 0)
                return;

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_closing)
                    return;

                var plot = block.Direction == MotorDirection.Reverse ? ReverseWavePlot : WavePlot;
                plot.Plot.Clear();

                var legend = plot.Plot.Legend;
                var manualLegendItems = new List<LegendItem>();
                legend.BackgroundFillStyle.Color = Colors.Transparent;
                legend.ShadowOffset = PixelOffset.Zero;
                legend.FontSize = 12;
                legend.FontColor = Colors.White;
                legend.FontName = Fonts.Sans;
                legend.IsVisible = true;
                legend.ManualItems = manualLegendItems;

                foreach (var (legendItem, signal) in signalList)
                {
                    manualLegendItems.Add(legendItem);
                    plot.Plot.PlottableList.Add(signal);
                }

                if (_autoY)
                    plot.Plot.Axes.AutoScaleY();
                else if (TryReadYAxisValues(out double yMin, out double yMax) && yMax > yMin)
                    plot.Plot.Axes.SetLimits(0, FixedWaveformDurationSeconds, yMin, yMax);

                plot.Plot.Axes.SetLimitsX(0, FixedWaveformDurationSeconds);

                plot.Refresh();
                UpdateAxisTextBoxes();
            });
        }
        finally
        {
            _renderLock.Release();
        }
    }

    public async Task ClearWaveformsAsync()
    {
        using var diagnosticTiming = AcquisitionDiagnostics.Measure("ui.waveform.clear");
        await _renderLock.WaitAsync();
        try
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                foreach (var plot in new[] { WavePlot, ReverseWavePlot })
                {
                    plot.Plot.Clear();
                    plot.Plot.Legend.IsVisible = false;
                    plot.Plot.Legend.ManualItems = new List<LegendItem>();
                    plot.Plot.Axes.SetLimitsX(0, FixedWaveformDurationSeconds);
                    plot.Refresh();
                }
            });
        }
        finally { _renderLock.Release(); }
    }

    private void ReverseWavePlot_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        ReverseWavePlot.Plot.Axes.SetLimitsX(0, FixedWaveformDurationSeconds);
        ReverseWavePlot.Refresh();
    }

    private static double[] CreateDisplayData(Memory<double> source, int step, double sensitivity, bool valuesAreScaled)
    {
        int displayLength = (source.Length + step - 1) / step;
        var data = new double[displayLength];
        var span = source.Span;

        for (int i = 0, j = 0; i < span.Length; i += step, j++)
            data[j] = valuesAreScaled ? span[i] : span[i] / sensitivity;

        return data;
    }

    private void AxisTextBox_LostFocus(object? sender, RoutedEventArgs e)
    {
        ApplyAxisTextBoxes();
    }

    private void AxisTextBox_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            ApplyAxisTextBoxes();
            e.Handled = true;
        }
    }

    private void WavePlot_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        WavePlot.Plot.Axes.SetLimitsX(0, FixedWaveformDurationSeconds);
        WavePlot.Refresh();
        UpdateAxisTextBoxes();
    }

    private void WavePlot_DoubleTapped(object? sender, TappedEventArgs e)
    {
        var point = e.GetPosition(WavePlot);
        const double edgeSize = 82;

        if (point.X <= edgeSize)
            FocusAxisTextBox(point.Y > WavePlot.Bounds.Height / 2 ? YAxisMinText : YAxisMaxText);
    }


    private void DetrForwardImage_DoubleTapped(object? sender, TappedEventArgs e)
    {
        OpenImage(_viewModel.DetrForwardImagePath);
    }

    private void DetrReverseImage_DoubleTapped(object? sender, TappedEventArgs e)
    {
        OpenImage(_viewModel.DetrReverseImagePath);
    }



    private async void SelectReplayTdms_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "选择TDMS文件",
                AllowMultiple = false,
                FileTypeFilter = new[]
                {
                    new FilePickerFileType("TDMS文件") { Patterns = new[] { "*.tdms", "*.TDMS" } },
                    FilePickerFileTypes.All
                }
            });

            string path = files.Count > 0 ? files[0].TryGetLocalPath() ?? string.Empty : string.Empty;
            if (!string.IsNullOrWhiteSpace(path))
                _viewModel.ReplaySelectedFilePath = path;
        }
        catch (Exception ex)
        {
            _viewModel.ReplayStatusText = "选择文件失败：" + ex.Message;
        }
    }

    private async void SelectHistoricalModel_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "选择历史推理使用的模型",
                AllowMultiple = false,
                FileTypeFilter = new[]
                {
                    new FilePickerFileType("六段模型或推理程序") { Patterns = new[] { "*.joblib", "*.exe", "*.py" } },
                    FilePickerFileTypes.All
                }
            });

            string path = files.Count > 0 ? files[0].TryGetLocalPath() ?? string.Empty : string.Empty;
            if (!string.IsNullOrWhiteSpace(path))
                _viewModel.HistoricalInferenceModelPath = path;
        }
        catch (Exception ex)
        {
            _viewModel.HistoricalInferenceStatusText = "选择模型失败";
            _viewModel.HistoricalInferenceDetailText = ex.Message;
        }
    }

    private async void SelectHistoricalDataFolder_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "选择历史TDMS数据目录",
                AllowMultiple = false
            });

            string path = folders.Count > 0 ? folders[0].TryGetLocalPath() ?? string.Empty : string.Empty;
            if (!string.IsNullOrWhiteSpace(path))
                _viewModel.HistoricalInferenceDataFolder = path;
        }
        catch (Exception ex)
        {
            _viewModel.HistoricalInferenceStatusText = "选择数据目录失败";
            _viewModel.HistoricalInferenceDetailText = ex.Message;
        }
    }

    private static void OpenImage(string imagePath)
    {
        if (string.IsNullOrWhiteSpace(imagePath) || !File.Exists(imagePath))
            return;

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = imagePath,
                UseShellExecute = true
            });
        }
        catch
        {
        }
    }

    private static void FocusAxisTextBox(TextBox textBox)
    {
        textBox.Focus();
        textBox.SelectAll();
    }

    private void AutoYAxis_Click(object? sender, RoutedEventArgs e)
    {
        _autoY = true;
        foreach (var plot in new[] { WavePlot, ReverseWavePlot })
        {
            plot.Plot.Axes.AutoScaleY();
            plot.Plot.Axes.SetLimitsX(0, FixedWaveformDurationSeconds);
            plot.Refresh();
        }
        UpdateAxisTextBoxes();
    }

    private void ApplyAxisTextBoxes()
    {
        if (_closing || !TryReadYAxisValues(out double yMin, out double yMax))
            return;

        if (yMax <= yMin)
            return;

        _autoY = false;
        foreach (var plot in new[] { WavePlot, ReverseWavePlot })
        {
            plot.Plot.Axes.SetLimits(0, FixedWaveformDurationSeconds, yMin, yMax);
            plot.Refresh();
        }
    }

    private bool TryReadYAxisValues(out double yMin, out double yMax)
    {
        bool ok1 = double.TryParse(YAxisMinText.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out yMin);
        bool ok2 = double.TryParse(YAxisMaxText.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out yMax);
        return ok1 && ok2;
    }

    private void UpdateAxisTextBoxes()
    {
        if (_closing)
            return;

        WavePlot.Plot.Axes.SetLimitsX(0, FixedWaveformDurationSeconds);
        var limits = WavePlot.Plot.Axes.GetLimits();
        XAxisMinText.Text = "0";
        XAxisMaxText.Text = FixedWaveformDurationSeconds.ToString("0", CultureInfo.InvariantCulture);
        YAxisMinText.Text = limits.Bottom.ToString("0.###", CultureInfo.InvariantCulture);
        YAxisMaxText.Text = limits.Top.ToString("0.###", CultureInfo.InvariantCulture);
    }

    private void Logs_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_closing || _viewModel.Logs.Count == 0)
                return;

            string latest = _viewModel.Logs[_viewModel.Logs.Count - 1];
            DebugLogList.ScrollIntoView(latest);
            TrainingLogList.ScrollIntoView(latest);
        }, DispatcherPriority.Background);
    }

    protected override void OnClosed(EventArgs e)
    {
        BeginProcessExitFallback();
        _closing = true;
        Opened -= ScopeWindow_Opened;
        KeyDown -= ScopeWindow_KeyDown;
        KeyUp -= ScopeWindow_KeyUp;
        _viewModel.Logs.CollectionChanged -= Logs_CollectionChanged;
        WavePlot.PointerReleased -= WavePlot_PointerReleased;
        WavePlot.DoubleTapped -= WavePlot_DoubleTapped;
        ReverseWavePlot.PointerReleased -= ReverseWavePlot_PointerReleased;
        _windowCts.Cancel();
        _viewModel.Dispose();
        WavePlot.Reset();
        ReverseWavePlot.Reset();
        _windowCts.Dispose();
        _renderLock.Dispose();

        if (global::Avalonia.Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            desktop.Shutdown();

        base.OnClosed(e);
        Environment.Exit(0);
    }

    private void BeginProcessExitFallback()
    {
        if (Interlocked.Exchange(ref _exitStarted, 1) == 1)
            return;

        Task.Run(async () =>
        {
            await Task.Delay(3000);
            try
            {
                Environment.Exit(0);
            }
            catch
            {
                Process.GetCurrentProcess().Kill();
            }
        });
    }
}
