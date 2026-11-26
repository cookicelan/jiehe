namespace Jiehe.Algocade.Core.Models;

public sealed record DetectionSettings
{
    public bool Enabled { get; init; } = true;
    public double WidthPixels { get; init; } = 60;
    public double LengthPixels { get; init; } = 128;
    public double AreaPixels { get; init; } = 15000;
    public int NgBoxCount { get; init; } = 2;
    public DetectionRules? ToRules()
    {
        Validate();
        return Enabled ? new(WidthPixels, LengthPixels, AreaPixels, NgBoxCount) : null;
    }
    public void Validate() => new DetectionRules(WidthPixels, LengthPixels, AreaPixels, NgBoxCount).Validate();
}
