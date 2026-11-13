using Avalonia.Media;
using Jiehe.Algocade.Core.Motion;

namespace Jiehe.Algocade.Desktop.ViewModels;

public sealed class MotionIoPoint(string label,string description):ObservableObject
{
    private bool? raw;
    public string Label { get; }=label;
    public string Description { get; }=description;
    public bool? Raw { get=>raw;set {if(Set(ref raw,value)){Changed(nameof(Text));Changed(nameof(Brush));}} }
    public string Text=>$"{Label}  {(Raw is null?"—":Raw==true?"1":"0")}   {Description}";
    public IBrush Brush=>Raw is null?Brushes.SlateGray:Raw==true?Brushes.DarkGreen:Brushes.DarkSlateGray;
}
public sealed class MotionIoViewModel(StationIoMap map):ObservableObject
{
    private bool isSelected;
    public bool IsSelected { get=>isSelected;set {if(Set(ref isSelected,value)){Changed(nameof(Title));Changed(nameof(SelectionBrush));}} }
    public string Title=>$"{map.Station} 工位 · 原始IO{(IsSelected?" · 已选择":"")}";
    public IBrush SelectionBrush=>IsSelected?Brushes.SteelBlue:Brushes.LightSlateGray;
    public IReadOnlyList<MotionIoPoint> Inputs { get; }=new[]{"顶针原位","顶针工作位","夹紧原位","夹紧工作位","横移原位","横移工作位","电机在位"}.Select((name,i)=>new MotionIoPoint("IN"+(map.FirstInput+i),name)).ToArray();
    public IReadOnlyList<MotionIoPoint> Outputs { get; }=new[]{"顶针阀","夹紧阀","横移阀"}.Select((name,i)=>new MotionIoPoint("OUT"+(map.FirstOutput+i),name)).ToArray();
    public void Apply(StationIoSnapshot? value)
    {
        var inputs=value?.Inputs;var outputs=value?.Outputs;
        for(int i=0;i<7;i++)Inputs[i].Raw=inputs?[i];
        for(int i=0;i<3;i++)Outputs[i].Raw=outputs?[i];
    }
}
