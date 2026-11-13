using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Interactivity;
using Avalonia.Media;
using Jiehe.Algocade.Desktop.ViewModels;

namespace Jiehe.Algocade.Desktop.Views;
public sealed partial class DirectionPanel : UserControl
{
    public DirectionPanel() => InitializeComponent();
    private void ExpandImage(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not DirectionViewModel { Image: not null } value) return;
        var image = new Image { Stretch = Stretch.Uniform };
        image.Bind(Image.SourceProperty, new Binding(nameof(DirectionViewModel.Image)));
        var window = new Window { Title = value.Title, Width = 1200, Height = 750, Background = Brushes.Black, DataContext = value, Content = image };
        if (TopLevel.GetTopLevel(this) is Window owner) window.Show(owner);
    }
}
