namespace Jiehe.Algocade.Core.Models;

public enum BoxCoordinateSpace { Pixels, Normalized }
public sealed record DetectionBox(double X1, double Y1, double X2, double Y2, double? Score = null, string? Label = null);
// All geometry below is relative to the ORIGINAL image, before UI scaling.
public sealed record DetectionGeometry(double DurationSeconds = 3, double PlotLeft = 0, double PlotTop = 0,
    double PlotWidth = 1, double PlotHeight = 1);
public sealed record DetectionRules(string CalibrationId, double MinDurationSeconds, double MaxDurationSeconds,
    double MinFrequencySpan, double MaxFrequencySpan, double MinArea, double MaxArea, double EventGapSeconds)
{
    public void Validate()
    {
        double[] values = [MinDurationSeconds, MaxDurationSeconds, MinFrequencySpan, MaxFrequencySpan, MinArea, MaxArea, EventGapSeconds];
        if (string.IsNullOrWhiteSpace(CalibrationId) || values.Any(x => !double.IsFinite(x)) ||
            MinDurationSeconds < 0 || MaxDurationSeconds <= MinDurationSeconds ||
            MinFrequencySpan < 0 || MaxFrequencySpan > 1 || MaxFrequencySpan <= MinFrequencySpan ||
            MinArea < 0 || MaxArea > 1 || MaxArea <= MinArea || EventGapSeconds < 0)
            throw new ArgumentException("目标检测二次判定阈值无效，须提供经复判确定的尺寸范围、合并间隔和标定版本。");
    }
}
public sealed record DetectionCandidate(int BoxIndex, double StartSeconds, double EndSeconds, double FrequencySpan,
    double Area, bool Accepted, string Reason);
public sealed record DetectionEvent(double StartSeconds, double EndSeconds, int[] BoxIndices);
public sealed record DetectionReview(DetectionBox[] NormalizedBoxes, DetectionBox[] DisplayBoxes,
    DetectionCandidate[] Candidates, DetectionEvent[] Events, bool Passed, string Reason, DetectionRules? Rules,
    DetectionGeometry Geometry)
{
    public bool SecondaryApplied { get; init; } = true;
    public int? EventCount => SecondaryApplied ? Events.Length : null;
}
