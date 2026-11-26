using Jiehe.Algocade.Core.Models;

namespace Jiehe.Algocade.Core.Services;

public static class DetectionReviewer
{
    private const double OverlapRatio = .25;

    public static DetectionReview Evaluate(IReadOnlyList<DetectionBox> raw, BoxCoordinateSpace space, int width, int height,
        DetectionRules? rules, DetectionGeometry geometry, bool clipToImage = false)
    {
        rules?.Validate();
        double[] axes = [geometry.DurationSeconds, geometry.PlotLeft, geometry.PlotTop, geometry.PlotWidth, geometry.PlotHeight];
        if (width <= 0 || height <= 0 || !Enum.IsDefined(space) || axes.Any(x => !double.IsFinite(x)) ||
            geometry.DurationSeconds <= 0 || geometry.PlotLeft < 0 || geometry.PlotTop < 0 ||
            geometry.PlotWidth <= 0 || geometry.PlotHeight <= 0 || geometry.PlotLeft + geometry.PlotWidth > 1 ||
            geometry.PlotTop + geometry.PlotHeight > 1 || raw.Count > 4096)
            throw new ArgumentException("目标检测原图尺寸、坐标范围、时间轴或框数量无效。");
        var boxes = raw.Select(box => Normalize(box, space, width, height, clipToImage)).ToArray();
        if (rules is null)
        {
            var allGroups = MergeGroups(boxes.Select((b, i) => new DetectionGroup(b, [i])));
            return new(boxes, allGroups.Select(g => g.Bounds).ToArray(), [], allGroups, boxes.Length == 0,
                "二次判定已关闭，沿用原模型口径：" + (boxes.Length == 0 ? "无框OK" : "有框NG"), null, geometry) { SecondaryApplied = false };
        }
        // Filter ORIGINAL boxes first. Rejected boxes neither bridge groups nor appear in the overlay.
        var candidates = boxes.Select((b, i) => Candidate(b, i, width, height, rules)).ToArray();
        var groups = MergeGroups(candidates.Where(c => c.Accepted).Select(c => new DetectionGroup(boxes[c.BoxIndex], [c.BoxIndex])));
        int upperCount=candidates.Count(c=>c.Accepted&&c.UpperExceeded.Length>0);
        bool passed = upperCount==0 && groups.Length < rules.NgBoxCount;
        string reason = $"原始框{boxes.Length}个，尺寸超限框{candidates.Count(c => c.Accepted)}个，融合后NG框{groups.Length}个" +
            (upperCount>0 ? $"，{upperCount}个原始NG框尺寸超过上限，直接判目标检测NG，不受数量门限限制"
             : passed ? $"，未达到{rules.NgBoxCount}个，目标检测OK" : $"，达到{rules.NgBoxCount}个，目标检测NG");
        return new(boxes, groups.Select(g => g.Bounds).ToArray(), candidates, groups, passed, reason, rules, geometry);
    }

    private static DetectionBox Normalize(DetectionBox b, BoxCoordinateSpace space, int width, int height, bool clipToImage)
    {
        if (new[] { b.X1, b.Y1, b.X2, b.Y2 }.Any(x => !double.IsFinite(x)) ||
            b.Score is { } score && (!double.IsFinite(score) || score < 0 || score > 1))
            throw new InvalidDataException("检测框存在非有限坐标或无效置信度。");
        double sx = space == BoxCoordinateSpace.Pixels ? width : 1, sy = space == BoxCoordinateSpace.Pixels ? height : 1;
        var value = b with { X1 = b.X1 / sx, X2 = b.X2 / sx, Y1 = b.Y1 / sy, Y2 = b.Y2 / sy };
        if (value.X2 <= value.X1 || value.Y2 <= value.Y1) throw new InvalidDataException("检测框角点顺序或尺寸无效。");
        if (clipToImage)
            value = value with { X1 = Math.Clamp(value.X1, 0, 1), X2 = Math.Clamp(value.X2, 0, 1), Y1 = Math.Clamp(value.Y1, 0, 1), Y2 = Math.Clamp(value.Y2, 0, 1) };
        if (value.X1 < 0 || value.Y1 < 0 || value.X2 > 1 || value.Y2 > 1 || value.X2 <= value.X1 || value.Y2 <= value.Y1)
            throw new InvalidDataException("检测框越界或两个角点顺序无效，请核对坐标单位和原图尺寸。");
        return value;
    }

    private static DetectionCandidate Candidate(DetectionBox b, int index, int imageWidth, int imageHeight, DetectionRules rules)
    {
        double width = (b.X2 - b.X1) * imageWidth, length = (b.Y2 - b.Y1) * imageHeight, area = width * length;
        var exceeded = new List<string>();
        // Normalization may add floating point rounding; equality must not become an exceedance.
        static bool Exceeds(double actual, double limit) => actual - limit > 1e-10 * Math.Max(1, Math.Max(actual, limit));
        if (Exceeds(width, rules.WidthPixels)) exceeded.Add("宽度超限");
        if (Exceeds(length, rules.LengthPixels)) exceeded.Add("长度超限");
        if (Exceeds(area, rules.AreaPixels)) exceeded.Add("面积超限");
        var upper=new List<string>();
        if(exceeded.Count>0)
        {
            if(rules.MaxWidthPixels is {} maxWidth && Exceeds(width,maxWidth))upper.Add("宽度超过上限");
            if(rules.MaxLengthPixels is {} maxLength && Exceeds(length,maxLength))upper.Add("长度超过上限");
            if(rules.MaxAreaPixels is {} maxArea && Exceeds(area,maxArea))upper.Add("面积超过上限");
        }
        return new(index, width, length, area, exceeded.Count != 0, exceeded.Count == 0 ? "未超过下限，不绘制" :
            string.Join("、", exceeded)+(upper.Count>0?"；"+string.Join("、",upper)+"，直接NG":"")) {UpperExceeded=upper.ToArray()};
    }

    public static DetectionBox[] MergeOverlapping(IReadOnlyList<DetectionBox> boxes)
        => MergeGroups(boxes.Select((b, i) => new DetectionGroup(b, [i]))).Select(g => g.Bounds).ToArray();

    private static DetectionGroup[] MergeGroups(IEnumerable<DetectionGroup> source)
    {
        var groups = source.ToArray();
        while (groups.Length > 1)
        {
            int[] parent = Enumerable.Range(0, groups.Length).ToArray();
            int Root(int i) { while (parent[i] != i) { parent[i] = parent[parent[i]]; i = parent[i]; } return i; }
            bool changed = false;
            for (int i = 0; i < groups.Length; i++)
                for (int j = i + 1; j < groups.Length; j++)
                {
                    var a = groups[i].Bounds; var b = groups[j].Bounds;
                    double intersectionWidth = Math.Min(a.X2, b.X2) - Math.Max(a.X1, b.X1);
                    double intersectionHeight = Math.Min(a.Y2, b.Y2) - Math.Max(a.Y1, b.Y1);
                    if (intersectionWidth <= 0 || intersectionHeight <= 0) continue;
                    double smallerArea = Math.Min((a.X2-a.X1)*(a.Y2-a.Y1), (b.X2-b.X1)*(b.Y2-b.Y1));
                    if (intersectionWidth * intersectionHeight / smallerArea + 1e-12 < OverlapRatio) continue;
                    int ri = Root(i), rj = Root(j);
                    if (ri == rj) continue;
                    parent[rj] = ri; changed = true;
                }
            if (!changed) break;
            groups = Enumerable.Range(0, groups.Length).GroupBy(Root).Select(indices =>
            {
                var members = indices.Select(i => groups[i]).ToArray();
                return new DetectionGroup(new(members.Min(g=>g.Bounds.X1),members.Min(g=>g.Bounds.Y1),
                    members.Max(g=>g.Bounds.X2),members.Max(g=>g.Bounds.Y2)), members.SelectMany(g=>g.SourceBoxIndices).Order().ToArray());
            }).ToArray();
            // Recheck the enlarged outer rectangles until no more groups meet the fixed overlap ratio.
        }
        return groups.OrderBy(g=>g.Bounds.X1).ThenBy(g=>g.Bounds.Y1).ThenBy(g=>g.Bounds.X2).ThenBy(g=>g.Bounds.Y2).ToArray();
    }
}
