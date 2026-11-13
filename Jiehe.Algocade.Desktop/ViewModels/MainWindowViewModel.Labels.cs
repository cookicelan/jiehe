using System.Collections.ObjectModel;
using Jiehe.Algocade.Core.Models;
using Jiehe.Algocade.Infrastructure.Persistence;

namespace Jiehe.Algocade.Desktop.ViewModels;

public sealed partial class MainWindowViewModel
{
    private string qualityLabel="OK",motorModel="01060732001",motorSeries="600",productionLine="A75";
    public ObservableCollection<string> QualityLabels { get; }=[];
    public IReadOnlyList<LabelCatalogViewModel> LabelCatalogs {get;private set;}=[];
    public ObservableCollection<string> MotorModelOptions { get; }=[];
    public ObservableCollection<string> MotorSeriesOptions { get; }=[];
    public ObservableCollection<string> ProductionLineOptions { get; }=[];
    public string QualityLabel {get=>qualityLabel;set{if(CaptureSettingsEnabled&&value is not null&&Set(ref qualityLabel,value))RefreshLabelSelections();}}
    public string MotorModel {get=>motorModel;set{if(CaptureSettingsEnabled&&Set(ref motorModel,value??""))RefreshLabelSelections();}}
    public string MotorSeries {get=>motorSeries;set{if(CaptureSettingsEnabled&&Set(ref motorSeries,value??""))RefreshLabelSelections();}}
    public string ProductionLine {get=>productionLine;set{if(CaptureSettingsEnabled&&Set(ref productionLine,value??""))RefreshLabelSelections();}}
    private void RefreshLabelSelections(){foreach(var catalog in LabelCatalogs)catalog.Refresh();}
    private void InitializeLabels(BenchSettings settings)
    {
        qualityLabel=settings.Labels.Quality;motorModel=settings.Labels.MotorModel;motorSeries=settings.Labels.MotorSeries;productionLine=settings.Labels.ProductionLine;
        SetOptions(QualityLabels,settings.LabelHistory?.QualityLabels is {Length:>0} quality?quality:["OK","NG"],qualityLabel);
        SetOptions(MotorModelOptions,settings.LabelHistory?.MotorModels??[],motorModel);
        SetOptions(MotorSeriesOptions,settings.LabelHistory?.MotorSeries??[],motorSeries);
        SetOptions(ProductionLineOptions,settings.LabelHistory?.ProductionLines??[],productionLine);
        LabelCatalogs=[
            new("标签",QualityLabels,()=>QualityLabel,x=>QualityLabel=x,()=>CaptureSettingsEnabled,SaveLabelCatalog,Error,16),
            new("电机型号",MotorModelOptions,()=>MotorModel,x=>MotorModel=x,()=>CaptureSettingsEnabled,SaveLabelCatalog,Error,32),
            new("电机系列",MotorSeriesOptions,()=>MotorSeries,x=>MotorSeries=x,()=>CaptureSettingsEnabled,SaveLabelCatalog,Error,16),
            new("产线",ProductionLineOptions,()=>ProductionLine,x=>ProductionLine=x,()=>CaptureSettingsEnabled,SaveLabelCatalog,Error,16)];
    }
    private CaptureLabels SnapshotLabels()
    {
        var labels=new CaptureLabels {Quality=QualityLabel.Trim(),MotorModel=MotorModel.Trim(),MotorSeries=MotorSeries.Trim(),ProductionLine=ProductionLine.Trim()};
        labels.Validate();
        SetOptions(QualityLabels,QualityLabels.ToArray(),labels.Quality);
        SetOptions(MotorModelOptions,MotorModelOptions.ToArray(),labels.MotorModel);
        SetOptions(MotorSeriesOptions,MotorSeriesOptions.ToArray(),labels.MotorSeries);
        SetOptions(ProductionLineOptions,ProductionLineOptions.ToArray(),labels.ProductionLine);
        return labels;
    }
    private CaptureLabelHistory SnapshotLabelHistory()=>new(){QualityLabels=QualityLabels.ToArray(),MotorModels=MotorModelOptions.ToArray(),MotorSeries=MotorSeriesOptions.ToArray(),ProductionLines=ProductionLineOptions.ToArray()};
    private void SaveLabelCatalog(){store.Save(SnapshotSettings());Status="标签设置已保存";Log(Status);}
    private static void SetOptions(ObservableCollection<string> target,IEnumerable<string> history,string selected)
    {
        var values=history.Concat([selected.Trim()]).Where(x=>!string.IsNullOrWhiteSpace(x)).Select(x=>x.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).TakeLast(50).ToArray();
        if(target.SequenceEqual(values))return;
        for(int i=target.Count-1;i>=0;i--)if(!values.Contains(target[i]))target.RemoveAt(i);
        foreach(string value in values)if(!target.Contains(value))target.Add(value);
    }
}
