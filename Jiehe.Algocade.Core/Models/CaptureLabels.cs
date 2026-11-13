using System.Globalization;

namespace Jiehe.Algocade.Core.Models;

/// <summary>Operator supplied dataset labels; quality is independent of inference verdicts.</summary>
public sealed record CaptureLabels
{
    public string Quality { get; init; }="OK";
    public string MotorModel { get; init; }="01060732001";
    public string MotorSeries { get; init; }="600";
    public string ProductionLine { get; init; }="A75";
    public void Validate()
    {
        ValidatePart(Quality,"采集标签",16);
        ValidatePart(MotorModel,"电机型号",32);ValidatePart(MotorSeries,"电机系列",16);ValidatePart(ProductionLine,"产线",16);
    }
    public static void ValidatePart(string? value,string name,int maximum)
    {
        if(string.IsNullOrWhiteSpace(value)||value.Trim().Length>maximum)throw new ArgumentException($"{name}须为1–{maximum}个字符。");
        if(value.Any(c=>char.IsControl(c)||"<>:\"/\\|?*".Contains(c)))throw new ArgumentException($"{name}不能包含文件名非法字符。");
    }
    public string Stem(DateTime timestamp)
    {
        Validate();
        return $"{Quality.Trim()}_{MotorModel.Trim()}_{MotorSeries.Trim()}_{ProductionLine.Trim()}_{timestamp.ToString("yyyyMMdd_HHmmss",CultureInfo.InvariantCulture)}";
    }
}

public sealed record CaptureLabelHistory
{
    public string[] QualityLabels { get; init; }=[];
    public string[] MotorModels { get; init; }=[];
    public string[] MotorSeries { get; init; }=[];
    public string[] ProductionLines { get; init; }=[];
    public void Validate()
    {
        foreach(var (values,name,max) in new[]{(QualityLabels,"采集标签",16),(MotorModels,"电机型号",32),(MotorSeries,"电机系列",16),(ProductionLines,"产线",16)})
        {
            if(values is null||values.Length>50)throw new ArgumentException("标签历史最多保留50项。");
            foreach(string value in values)CaptureLabels.ValidatePart(value,name,max);
        }
    }
}
