using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.Platform.Storage;
using Jiehe.Algocade.Desktop.ViewModels;

namespace Jiehe.Algocade.Desktop;

public sealed partial class MainWindow : Window
{
    private readonly DispatcherTimer refresh = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private bool closing, allowClose;
    private async void ChooseSvmModel(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel model || !model.CaptureSettingsEnabled) return;
        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "选择综合指标分类模型", AllowMultiple = false,
                FileTypeFilter = [new FilePickerFileType("综合指标分类模型") { Patterns = ["*.joblib"] }]
            });
            if (model.CaptureSettingsEnabled && files.Count > 0 && files[0].TryGetLocalPath() is {} path) model.SvmModelPath = path;
        }
        catch (Exception ex) { model.Error(ex); }
    }
    private void OpenLabelChoices(object? sender,Avalonia.Interactivity.RoutedEventArgs e)
    {
        if(sender is Button{Tag:string name}&&this.FindControl<AutoCompleteBox>(name) is {} box&&box.IsEffectivelyEnabled)
        {
            bool open=!box.IsDropDownOpen;
            box.Focus();if(open)box.PopulateComplete();box.IsDropDownOpen=open;
        }
    }
    public MainWindow() : this(new MainWindowViewModel(), autoConnect:true) { }
    public MainWindow(MainWindowViewModel model,bool autoConnect=false)
    {
        InitializeComponent(); DataContext = model;
        refresh.Tick += (_, _) =>
        {
            try
            {
                var viewers=new[]{this.FindControl<ScrollViewer>("RuntimeLogScroll"),this.FindControl<ScrollViewer>("ExpandedLogScroll")};
                var follow=viewers.Where(v=>v is not null&&v.Offset.Y+v.Viewport.Height>=v.Extent.Height-4).ToArray();
                model.Refresh();
                Dispatcher.UIThread.Post(()=>{foreach(var viewer in follow)viewer!.ScrollToEnd();},DispatcherPriority.Background);
            }
            catch (Exception ex) { model.Error(ex); }
        };
        Opened += async (_, _) =>
        {
            refresh.Start();
            if(autoConnect)try {await model.InitializeAsync();}catch(Exception ex){model.Error(ex);}
        };
        Closing += OnClosing;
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
