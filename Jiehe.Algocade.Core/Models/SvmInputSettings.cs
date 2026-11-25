namespace Jiehe.Algocade.Core.Models;

/// <summary>One captured pair's immutable inference configuration.</summary>
public sealed record SvmInputSettings
{
    public string ModelPath { get; init; } = "";
    public double ForwardDivisor { get; init; } = 1;
    public double ReverseDivisor { get; init; } = 1;

    public void Validate()
    {
        if (ModelPath is null || (ModelPath.Length > 0 &&
            (!Path.IsPathFullyQualified(ModelPath) || !string.Equals(Path.GetExtension(ModelPath), ".joblib", StringComparison.OrdinalIgnoreCase))))
            throw new ArgumentException("综合指标分类模型须为joblib文件的绝对路径；留空使用随程序提供的模型。");
        ValidateDivisor(ForwardDivisor); ValidateDivisor(ReverseDivisor);
    }

    public static void ValidateDivisor(double value)
    {
        if (!double.IsFinite(value) || value <= 0) throw new ArgumentException("综合指标分类归一化除数必须是大于零的有限数。");
    }

    public static double[] Divide(double[] source, double divisor)
    {
        ValidateDivisor(divisor);
        var result = new double[source.Length];
        for (int i = 0; i < source.Length; i++)
        {
            result[i] = source[i] / divisor;
            if (!double.IsFinite(result[i])) throw new ArgumentException("综合指标分类归一化产生非有限数，请检查波形及除数。");
        }
        return result;
    }
}

public sealed record SvmSettings
{
    public string ModelPath { get; init; } = "";
    public double AForwardDivisor { get; init; } = 1;
    public double AReverseDivisor { get; init; } = 1;
    public double BForwardDivisor { get; init; } = 1;
    public double BReverseDivisor { get; init; } = 1;
    public SvmInputSettings ForStation(StationId station) => station switch
    {
        StationId.A => new() { ModelPath = ModelPath, ForwardDivisor = AForwardDivisor, ReverseDivisor = AReverseDivisor },
        StationId.B => new() { ModelPath = ModelPath, ForwardDivisor = BForwardDivisor, ReverseDivisor = BReverseDivisor },
        _ => throw new ArgumentOutOfRangeException(nameof(station))
    };
    public void Validate() { ForStation(StationId.A).Validate(); ForStation(StationId.B).Validate(); }
}
