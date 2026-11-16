using Avalonia.Controls;
using Avalonia.Threading;
using Jiehe.Algocade.Desktop.Composition;
using Jiehe.Algocade.Desktop.ViewModels;

namespace Jiehe.Algocade.Desktop;

public sealed partial class MainWindow : Window
{
    private readonly DispatcherTimer refresh = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private bool closing, allowClose;
    public MainWindow() : this(new MainWindowViewModel(new DashboardServices())) { }
    public MainWindow(MainWindowViewModel model)
    {
        InitializeComponent(); DataContext = model;
        refresh.Tick += (_, _) => { try { model.Refresh(); } catch (Exception ex) { model.Error(ex); } };
        Opened += (_, _) => refresh.Start(); Closing += OnClosing;
        Closed += (_, _) => refresh.Stop();
    }
    private async void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (allowClose) return;
        e.Cancel = true;
        if (closing) return;
        closing = true; refresh.Stop();
        try { if (DataContext is MainWindowViewModel model) await model.DisposeAsync(); }
        catch (Exception ex) { if (DataContext is MainWindowViewModel model) { model.Error(ex); model.Refresh(); } }
        finally { allowClose = true; Close(); }
    }
}
