using Jiehe.Algocade.Core;

namespace Jiehe.Algocade.Desktop.ViewModels;

public sealed class OutputJogPointViewModel(MainWindowViewModel owner,int number,string description):ObservableObject
{
    private bool? raw;
    public int Number { get; }=number;
    public string Label=>$"OUT{Number} · {description}";
    public bool? Raw { get=>raw;private set {if(Set(ref raw,value)){Changed(nameof(State));Changed(nameof(ToggleText));}} }
    public string State=>Raw is null?"—":Raw==true?"1 · 已开启":"0 · 已关闭";
    public string ToggleText=>Raw==true?"关闭":"开启";
    public AsyncCommand ToggleCommand { get; }=new(()=>owner.ToggleOutputAsync(number),owner.Error,()=>owner.CanToggleOutputs);
    public void Refresh(bool? value)
    {
        Raw=value;ToggleCommand.Refresh();
    }
}
