namespace Jiehe.Algocade.Core.Models;

public sealed record DetectionSettings
{
    public bool Enabled { get; init; } = true;
    public double WidthPixels { get; init; } = 60;
    public double LengthPixels { get; init; } = 128;
    public double AreaPixels { get; init; } = 15000;
    public int NgBoxCount { get; init; } = 2;
    public double? MaxWidthPixels { get; init; }
    public double? MaxLengthPixels { get; init; }
    public double? MaxAreaPixels { get; init; }
    public DetectionRules? ToRules()
    {
        Validate();
        return Enabled ? Rules() : null;
    }
    private DetectionRules Rules() => new(WidthPixels, LengthPixels, AreaPixels, NgBoxCount)
        { MaxWidthPixels=MaxWidthPixels, MaxLengthPixels=MaxLengthPixels, MaxAreaPixels=MaxAreaPixels };
    public void Validate() => Rules().Validate();
}
