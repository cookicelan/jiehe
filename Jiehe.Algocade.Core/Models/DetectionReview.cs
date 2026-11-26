namespace Jiehe.Algocade.Core.Models;

public enum BoxCoordinateSpace { Pixels, Normalized }
public sealed record DetectionBox(double X1, double Y1, double X2, double Y2, double? Score = null, string? Label = null);
// All geometry below is relative to the ORIGINAL image, before UI scaling.
public sealed record DetectionGeometry(double DurationSeconds = 3, double PlotLeft = 0, double PlotTop = 0,
    double PlotWidth = 1, double PlotHeight = 1);
public sealed record DetectionRules(double WidthPixels, double LengthPixels, double AreaPixels, int NgBoxCount)
{
    public double? MaxWidthPixels { get; init; }
    public double? MaxLengthPixels { get; init; }
    public double? MaxAreaPixels { get; init; }
    public void Validate()
    {
        if (new[] { WidthPixels, LengthPixels, AreaPixels }.Any(x => !double.IsFinite(x) || x < 0) || NgBoxCount is < 1 or > 4096)
            throw new ArgumentException("宽度、长度、面积门限须为非负像素值；NG框数量须为1–4096。");
        foreach(var (lower,upper) in new[]{(WidthPixels,MaxWidthPixels),(LengthPixels,MaxLengthPixels),(AreaPixels,MaxAreaPixels)})
            if(upper is {} value && (!double.IsFinite(value)||value<lower))
                throw new ArgumentException("尺寸上限须为有限数且不能低于对应下限；留空表示不启用该项上限。");
    }
}
public sealed record DetectionCandidate(int BoxIndex, double WidthPixels, double LengthPixels,
    double AreaPixels, bool Accepted, string Reason)
{
    public string[] UpperExceeded { get; init; } = [];
}
public sealed record DetectionGroup(DetectionBox Bounds, int[] SourceBoxIndices);
public sealed record DetectionReview(DetectionBox[] NormalizedBoxes, DetectionBox[] DisplayBoxes,
    DetectionCandidate[] Candidates, DetectionGroup[] MergedGroups, bool Passed, string Reason, DetectionRules? Rules,
    DetectionGeometry Geometry)
{
    public bool SecondaryApplied { get; init; } = true;
    public string Algorithm => "raw-pixel-lower-upper-then-overlap25-v3";
    public double MergeOverlapRatio => .25;
    public string MergeOverlapBasis => "intersection-over-smaller-area";
    public int? NgBoxCount => SecondaryApplied ? MergedGroups.Length : null;
    public int? UpperLimitNgCount => SecondaryApplied ? Candidates.Count(c=>c.Accepted&&c.UpperExceeded.Length>0) : null;
}
