using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using BRCDAQdemo.Core;
using BRCDAQdemo.Core.ViewModels;
using ScottPlot;
using ScottPlot.DataSources;
using ScottPlot.Plottables;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace BRCDAQdemo.Avalonia.Views;

public partial class ScopeWindow : Window, IRenderable
{
    private static readonly ScottPlot.Palettes.Category10 Palette = new();
    private const int MaxDisplayPointsPerChannel = 20000;
    private readonly SemaphoreSlim _renderLock = new(1, 1);
    private readonly ScopeWindowViewModel _viewModel;
    private readonly CancellationTokenSource _windowCts = new();
    private bool _autoX = true;
    private bool _autoY = true;
    private bool _closing;
    private int _exitStarted;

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
        Opened += ScopeWindow_Opened;
    }

    private async void ScopeWindow_Opened(object? sender, EventArgs e)
    {
        try
        {
            bool connected = await _viewModel.AutoScanAndConnectAsync();
            if (!connected && !_closing && !_windowCts.IsCancellationRequested)
                await ErrorDialog.ShowAsync(this, "采集卡已断联", "未扫描到可用采集卡，请检查 USB/网线、电源和驱动后在调试界面点击“扫描/重连”。");
            else if (connected && !_closing && !_windowCts.IsCancellationRequested)
                _ = _viewModel.PreloadInferenceServiceAsync();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void ApplyDarkTheme()
    {
        WavePlot.Plot.FigureBackground.Color = new Color("#1c1c1e");
        WavePlot.Plot.Axes.Color(new Color("#888888"));
        WavePlot.Plot.Grid.XAxisStyle.FillColor1 = new Color("#888888").WithAlpha(10);
        WavePlot.Plot.Grid.YAxisStyle.FillColor1 = new Color("#888888").WithAlpha(10);
        WavePlot.Plot.Grid.XAxisStyle.MajorLineStyle.Color = Colors.White.WithAlpha(15);
        WavePlot.Plot.Grid.YAxisStyle.MajorLineStyle.Color = Colors.White.WithAlpha(15);
        WavePlot.Plot.Grid.XAxisStyle.MinorLineStyle.Color = Colors.White.WithAlpha(5);
        WavePlot.Plot.Grid.YAxisStyle.MinorLineStyle.Color = Colors.White.WithAlpha(5);
        WavePlot.Plot.Grid.XAxisStyle.MinorLineStyle.Width = 1;
        WavePlot.Plot.Grid.YAxisStyle.MinorLineStyle.Width = 1;
        WavePlot.Plot.Axes.Margins(0, 0);
        WavePlot.PointerReleased += WavePlot_PointerReleased;
        WavePlot.DoubleTapped += WavePlot_DoubleTapped;
    }

    private void ConfigurePlotMenu()
    {
        var menu = new ContextMenu();
        var autoX = new MenuItem { Header = "自动X轴" };
        autoX.Click += AutoXAxis_Click;
        var autoY = new MenuItem { Header = "自动Y轴" };
        autoY.Click += AutoYAxis_Click;
        menu.Items.Add(autoX);
        menu.Items.Add(autoY);
        WavePlot.ContextMenu = menu;
    }

    public async Task Render(AcquisitionBlock block)
    {
        if (_closing || block.ChannelProperties.Count == 0)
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

                WavePlot.Plot.Clear();

                var legend = WavePlot.Plot.Legend;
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
                    WavePlot.Plot.PlottableList.Add(signal);
                }

                if (_autoX && _autoY)
                    WavePlot.Plot.Axes.AutoScale();
                else if (_autoX)
                    WavePlot.Plot.Axes.AutoScaleX();
                else if (_autoY)
                    WavePlot.Plot.Axes.AutoScaleY();

                if (!_autoX || !_autoY)
                    ApplyAxisTextBoxes();

                WavePlot.Refresh();
                UpdateAxisTextBoxes();
            });
        }
        finally
        {
            _renderLock.Release();
        }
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
        UpdateAxisTextBoxes();
    }

    private void WavePlot_DoubleTapped(object? sender, TappedEventArgs e)
    {
        var point = e.GetPosition(WavePlot);
        const double edgeSize = 82;

        if (point.Y >= WavePlot.Bounds.Height - edgeSize)
        {
            FocusAxisTextBox(point.X < WavePlot.Bounds.Width / 2 ? XAxisMinText : XAxisMaxText);
            return;
        }

        if (point.X <= edgeSize)
            FocusAxisTextBox(point.Y > WavePlot.Bounds.Height / 2 ? YAxisMinText : YAxisMaxText);
    }

    private void Top8FeatureImage_DoubleTapped(object? sender, TappedEventArgs e)
    {
        OpenImage(_viewModel.Top8FeatureImagePath);
    }

    private void RtdetrForwardImage_DoubleTapped(object? sender, TappedEventArgs e)
    {
        OpenImage(_viewModel.RtdetrForwardImagePath);
    }

    private void RtdetrReverseImage_DoubleTapped(object? sender, TappedEventArgs e)
    {
        OpenImage(_viewModel.RtdetrReverseImagePath);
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

    private void AutoXAxis_Click(object? sender, RoutedEventArgs e)
    {
        _autoX = true;
        WavePlot.Plot.Axes.AutoScaleX();
        WavePlot.Refresh();
        UpdateAxisTextBoxes();
    }

    private void AutoYAxis_Click(object? sender, RoutedEventArgs e)
    {
        _autoY = true;
        WavePlot.Plot.Axes.AutoScaleY();
        WavePlot.Refresh();
        UpdateAxisTextBoxes();
    }

    private void ApplyAxisTextBoxes()
    {
        if (_closing || !TryReadAxisValues(out double xMin, out double xMax, out double yMin, out double yMax))
            return;

        if (xMax <= xMin || yMax <= yMin)
            return;

        _autoX = false;
        _autoY = false;
        WavePlot.Plot.Axes.SetLimits(xMin, xMax, yMin, yMax);
        WavePlot.Refresh();
    }

    private bool TryReadAxisValues(out double xMin, out double xMax, out double yMin, out double yMax)
    {
        bool ok1 = double.TryParse(XAxisMinText.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out xMin);
        bool ok2 = double.TryParse(XAxisMaxText.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out xMax);
        bool ok3 = double.TryParse(YAxisMinText.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out yMin);
        bool ok4 = double.TryParse(YAxisMaxText.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out yMax);
        return ok1 && ok2 && ok3 && ok4;
    }

    private void UpdateAxisTextBoxes()
    {
        if (_closing)
            return;

        var limits = WavePlot.Plot.Axes.GetLimits();
        XAxisMinText.Text = limits.Left.ToString("0.###", CultureInfo.InvariantCulture);
        XAxisMaxText.Text = limits.Right.ToString("0.###", CultureInfo.InvariantCulture);
        YAxisMinText.Text = limits.Bottom.ToString("0.###", CultureInfo.InvariantCulture);
        YAxisMaxText.Text = limits.Top.ToString("0.###", CultureInfo.InvariantCulture);
    }

    protected override void OnClosed(EventArgs e)
    {
        BeginProcessExitFallback();
        _closing = true;
        Opened -= ScopeWindow_Opened;
        WavePlot.PointerReleased -= WavePlot_PointerReleased;
        WavePlot.DoubleTapped -= WavePlot_DoubleTapped;
        _windowCts.Cancel();
        _viewModel.Dispose();
        WavePlot.Reset();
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
