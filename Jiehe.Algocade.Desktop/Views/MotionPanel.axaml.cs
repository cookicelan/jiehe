using Avalonia.Controls;
using Avalonia.Input;
using Jiehe.Algocade.Desktop.ViewModels;
namespace Jiehe.Algocade.Desktop.Views;
public sealed partial class MotionPanel:UserControl
{
    public MotionPanel()=>InitializeComponent();
    private void SelectStationA(object? sender,PointerPressedEventArgs e){if(DataContext is MainWindowViewModel model)model.SelectedMotionStation=0;}
    private void SelectStationB(object? sender,PointerPressedEventArgs e){if(DataContext is MainWindowViewModel model)model.SelectedMotionStation=1;}
}
