using Jiehe.Algocade.Core.Models;

namespace Jiehe.Algocade.Core.Services;

public static class DetectionReviewer
{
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
            return new(boxes, MergeOverlapping(boxes), [], [], boxes.Length == 0,
                "二次判定未标定，沿用原模型口径：" + (boxes.Length == 0 ? "无框OK" : "有框NG"), null, geometry) { SecondaryApplied = false };
        var candidates = boxes.Select((b, i) => Candidate(b, i, rules, geometry)).ToArray();
        // Merge candidate time intervals only. Frequency bands from the same instant count once.
        var events = new List<DetectionEvent>();
        foreach (var c in candidates.Where(c => c.Accepted).OrderBy(c => c.StartSeconds).ThenBy(c => c.BoxIndex))
        {
            if (events.Count == 0 || c.StartSeconds - events[^1].EndSeconds > rules.EventGapSeconds + 1e-10)
                events.Add(new(c.StartSeconds, c.EndSeconds, [c.BoxIndex]));
            else
            {
                var previous = events[^1];
                events[^1] = previous with { EndSeconds = Math.Max(previous.EndSeconds, c.EndSeconds), BoxIndices = [.. previous.BoxIndices, c.BoxIndex] };
            }
        }
        bool passed = events.Count < 2;
        string reason = events.Count switch
        {
            0 => boxes.Length == 0 ? "未检出框，目标检测OK" : "无卡顿候选，仅尺寸不符合卡顿条件的框，目标检测OK",
            1 => "仅1次独立卡顿，按验收口径判OK",
            _ => $"{events.Count}次独立卡顿，按验收口径判NG"
        };
        return new(boxes, MergeOverlapping(boxes), candidates, events.ToArray(), passed, reason, rules, geometry);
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

    private static DetectionCandidate Candidate(DetectionBox b, int index, DetectionRules r, DetectionGeometry g)
    {
        // Intersect with the configured plotting area; legends/margins cannot become events.
        double x1 = Math.Max(b.X1, g.PlotLeft), x2 = Math.Min(b.X2, g.PlotLeft + g.PlotWidth);
        double y1 = Math.Max(b.Y1, g.PlotTop), y2 = Math.Min(b.Y2, g.PlotTop + g.PlotHeight);
        if (x2 <= x1 || y2 <= y1) return new(index, 0, 0, 0, 0, false, "框位于有效时频区域外");
        double start = (x1 - g.PlotLeft) / g.PlotWidth * g.DurationSeconds;
        double end = (x2 - g.PlotLeft) / g.PlotWidth * g.DurationSeconds;
        double span = (y2 - y1) / g.PlotHeight, area = (x2 - x1) / g.PlotWidth * span;
        const double epsilon = 1e-10;
        string reason = end - start < r.MinDurationSeconds - epsilon || end - start > r.MaxDurationSeconds + epsilon ? "时间跨度不符合卡顿候选"
            : span < r.MinFrequencySpan - epsilon || span > r.MaxFrequencySpan + epsilon ? "频带跨度不符合卡顿候选"
            : area < r.MinArea - epsilon || area > r.MaxArea + epsilon ? "面积不符合卡顿候选" : "卡顿候选";
        return new(index, start, end, span, area, reason == "卡顿候选", reason);
    }

    public static DetectionBox[] MergeOverlapping(IReadOnlyList<DetectionBox> boxes)
    {
        // Connected components are computed on ORIGINAL rectangles, not expanding outer rectangles.
        int[] parent = Enumerable.Range(0, boxes.Count).ToArray();
        int Root(int i) { while (parent[i] != i) { parent[i] = parent[parent[i]]; i = parent[i]; } return i; }
        for (int i = 0; i < boxes.Count; i++)
            for (int j = i + 1; j < boxes.Count; j++)
            {
                var a = boxes[i]; var b = boxes[j];
                if (Math.Max(a.X1, b.X1) < Math.Min(a.X2, b.X2) && Math.Max(a.Y1, b.Y1) < Math.Min(a.Y2, b.Y2))
                    parent[Root(j)] = Root(i);
            }
        return Enumerable.Range(0, boxes.Count).GroupBy(Root).Select(indices =>
        {
            var group = indices.Select(i => boxes[i]).ToArray();
            return new DetectionBox(group.Min(b => b.X1), group.Min(b => b.Y1), group.Max(b => b.X2), group.Max(b => b.Y2));
        }).ToArray();
    }
}
