using Jiehe.Algocade.Core.Models;

namespace Jiehe.Algocade.Desktop.ViewModels;

public sealed partial class MainWindowViewModel
{
    private string svmModelPath = "";
    private double aForwardDivisor = 1, aReverseDivisor = 1, bForwardDivisor = 1, bReverseDivisor = 1;
    public string SvmModelPath { get => svmModelPath; set => Set(ref svmModelPath, value); }
    public double AForwardDivisor { get => aForwardDivisor; set => Set(ref aForwardDivisor, value); }
    public double AReverseDivisor { get => aReverseDivisor; set => Set(ref aReverseDivisor, value); }
    public double BForwardDivisor { get => bForwardDivisor; set => Set(ref bForwardDivisor, value); }
    public double BReverseDivisor { get => bReverseDivisor; set => Set(ref bReverseDivisor, value); }

    private void InitializeSvmSettings(SvmSettings value)
    {
        SvmModelPath = value.ModelPath;
        AForwardDivisor = value.AForwardDivisor; AReverseDivisor = value.AReverseDivisor;
        BForwardDivisor = value.BForwardDivisor; BReverseDivisor = value.BReverseDivisor;
    }
    private SvmSettings SnapshotSvmSettings() => new()
    {
        ModelPath = SvmModelPath.Trim(), AForwardDivisor = AForwardDivisor, AReverseDivisor = AReverseDivisor,
        BForwardDivisor = BForwardDivisor, BReverseDivisor = BReverseDivisor
    };
}
