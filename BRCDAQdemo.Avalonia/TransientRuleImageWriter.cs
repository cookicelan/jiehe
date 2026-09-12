using BRCDAQdemo.Core;
using SkiaSharp;
using System;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace BRCDAQdemo.Avalonia;

public sealed class TransientRuleImageWriter : ITransientRuleImageWriter
{
    private const int Width = 1800;
    private const int Height = 660;
    private static readonly SKColor Ink = new(31, 41, 55);
    private static readonly SKColor Muted = new(91, 103, 119);
    private static readonly SKColor Grid = new(222, 228, 235);
    private static readonly SKColor Teal = new(23, 109, 121);
    private static readonly SKColor Magenta = new(154, 63, 102);
    private static readonly SKColor Orange = new(224, 122, 54);
    private static readonly SKColor Red = new(205, 43, 49);
    private static readonly SKColor Green = new(20, 130, 83);

    public Task WriteAsync(
        string outputPath,
        string forwardFileName,
        string reverseFileName,
        TransientRuleEvaluation evaluation,
        CancellationToken cancellationToken)
    {
        return Task.Run(() => Draw(outputPath, forwardFileName, reverseFileName, evaluation, cancellationToken), cancellationToken);
    }

    private static void Draw(
        string outputPath,
        string forwardFileName,
        string reverseFileName,
        TransientRuleEvaluation evaluation,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string? directory = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrWhiteSpace(directory))
            Directory.CreateDirectory(directory);

        using var bitmap = new SKBitmap(Width, Height, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var canvas = new SKCanvas(bitmap);
        using SKTypeface typeface = SKTypeface.FromFamilyName("Microsoft YaHei") ?? SKTypeface.Default;
        canvas.Clear(SKColors.White);

        DrawHeader(canvas, typeface, evaluation);
        var rmsRect = new SKRect(105, 215, 1700, 470);
        if (evaluation.DisplayPeriodicRule)
            DrawPeriodicChart(canvas, typeface, rmsRect, evaluation, cancellationToken);
        else if (evaluation.DisplayHighFrequencyShadow)
            DrawHighFrequencyShadowChart(canvas, typeface, rmsRect, evaluation, cancellationToken);
        else
            DrawRmsChart(canvas, typeface, rmsRect, evaluation, cancellationToken);
        DrawFooter(canvas, typeface, forwardFileName, reverseFileName, evaluation);

        using SKImage image = SKImage.FromBitmap(bitmap);
        using SKData data = image.Encode(SKEncodedImageFormat.Png, 95);
        using FileStream stream = File.Create(outputPath);
        data.SaveTo(stream);
    }

    private static void DrawHeader(SKCanvas canvas, SKTypeface typeface, TransientRuleEvaluation evaluation)
    {
        using var title = CreateTextStyle(typeface, 34, Ink, true);
        SKColor statusColor = evaluation.IsNg ? Red : evaluation.HighFrequencyShadow.Triggered ? Orange : Green;
        using var status = CreateTextStyle(typeface, 30, statusColor, true);
        using var detail = CreateTextStyle(typeface, 21, Muted, false);
        DrawText(canvas, "通道1异音前置规则结果", 105, 66, title);
        string statusText = evaluation.IsNg
            ? "判定：NG（规则直接拦截）"
            : evaluation.HighFrequencyShadow.Triggered
                ? "判定：通过（高频线谱影子命中，继续模型）"
                : "判定：通过（继续进入模型）";
        DrawText(canvas, statusText, 105, 112, status);
        string summary = evaluation.DisplaySummaryText
            .Replace("\r\n", "；")
            .Replace("\n", "；");
        DrawFittedText(canvas, LocalizeUnits(summary), 105, 153, Width - 210, detail, 15);
    }

    private static void DrawRmsChart(
        SKCanvas canvas,
        SKTypeface typeface,
        SKRect rect,
        TransientRuleEvaluation evaluation,
        CancellationToken cancellationToken)
    {
        TransientRuleBranchResult branch = evaluation.DisplayBranchResult;
        int branchIndex = branch.Branch - 1;
        double maximumRatio = branch.BaseThresholdRatio;
        maximumRatio = Math.Max(maximumRatio, MaxRatio(evaluation.Forward, branchIndex));
        maximumRatio = Math.Max(maximumRatio, MaxRatio(evaluation.Reverse, branchIndex));
        double yMaximum = Math.Max(2.5, Math.Ceiling(maximumRatio * 1.12 * 2) / 2);
        double totalDuration = evaluation.Forward.DurationSeconds + evaluation.Reverse.DurationSeconds;

        using var axis = new SKPaint { Color = Ink, StrokeWidth = 2, IsAntialias = true, Style = SKPaintStyle.Stroke };
        using var grid = new SKPaint { Color = Grid, StrokeWidth = 1, IsAntialias = true };
        using var label = CreateTextStyle(typeface, 17, Muted, false);
        using var heading = CreateTextStyle(typeface, 23, Ink, true);
        string background = branch.UsesLocalBackground ? "505毫秒局部背景" : "同方向整体背景";
        DrawText(canvas, "频带均方根相对倍数（" + LocalizeUnits(branch.BandText) + "，20毫秒窗口，" + background + "）", rect.Left, rect.Top - 24, heading);

        for (double tick = 0; tick <= yMaximum + 1e-9; tick += 0.5)
        {
            float y = MapY(tick, 0, yMaximum, rect);
            canvas.DrawLine(rect.Left, y, rect.Right, y, grid);
            DrawText(canvas, tick.ToString("0.0", CultureInfo.InvariantCulture), rect.Left - 48, y + 6, label);
        }
        for (int second = 0; second <= (int)Math.Round(totalDuration); second++)
        {
            float x = MapX(second, totalDuration, rect);
            canvas.DrawLine(x, rect.Top, x, rect.Bottom, grid);
            DrawText(canvas, second.ToString(CultureInfo.InvariantCulture), x - 5, rect.Bottom + 26, label);
        }
        canvas.DrawRect(rect, axis);

        using var threshold = new SKPaint
        {
            Color = Red,
            StrokeWidth = 3,
            IsAntialias = true,
            PathEffect = SKPathEffect.CreateDash(new[] { 14f, 9f }, 0)
        };
        float thresholdY = MapY(branch.BaseThresholdRatio, 0, yMaximum, rect);
        canvas.DrawLine(rect.Left, thresholdY, rect.Right, thresholdY, threshold);
        using var thresholdLabel = CreateTextStyle(typeface, 17, Red, true);
        DrawText(canvas, "判定阈值 " + branch.BaseThresholdRatio.ToString("0.000", CultureInfo.InvariantCulture)
            + "倍 / " + branch.BaseThresholdDb.ToString("0.00", CultureInfo.InvariantCulture) + "分贝", rect.Right - 285, thresholdY - 9, thresholdLabel);

        DrawCurve(canvas, rect, evaluation.Forward, branchIndex, 0, totalDuration, yMaximum, branch.BaseThresholdDb, Teal, cancellationToken);
        DrawCurve(canvas, rect, evaluation.Reverse, branchIndex, evaluation.Forward.DurationSeconds, totalDuration, yMaximum, branch.BaseThresholdDb, Magenta, cancellationToken);

        using var divider = new SKPaint
        {
            Color = new SKColor(100, 110, 124),
            StrokeWidth = 2,
            PathEffect = SKPathEffect.CreateDash(new[] { 6f, 6f }, 0)
        };
        float dividerX = MapX(evaluation.Forward.DurationSeconds, totalDuration, rect);
        canvas.DrawLine(dividerX, rect.Top, dividerX, rect.Bottom, divider);
        using var directionLabel = CreateTextStyle(typeface, 18, Ink, true);
        DrawText(canvas, "正转", rect.Left + 12, rect.Top + 28, directionLabel);
        DrawText(canvas, "反转", dividerX + 12, rect.Top + 28, directionLabel);
        DrawText(canvas, "拼接时间（秒）", rect.MidX - 55, rect.Bottom + 52, label);
        DrawVerticalLabel(canvas, typeface, "均方根相对倍数", 35, rect.MidY + 55);

        DrawPeakMarker(canvas, rect, branch.BasePeak, evaluation.Forward.DurationSeconds, totalDuration, yMaximum);
    }

    private static void DrawPeriodicChart(
        SKCanvas canvas,
        SKTypeface typeface,
        SKRect rect,
        TransientRuleEvaluation evaluation,
        CancellationToken cancellationToken)
    {
        PeriodicRuleDirectionResult forward = evaluation.PeriodicRule.Forward;
        PeriodicRuleDirectionResult reverse = evaluation.PeriodicRule.Reverse;
        PeriodicRuleDirectionResult display = evaluation.PeriodicRule.DisplayDirection;
        double yMinimum = -10;
        double yMaximum = Math.Max(35, Math.Ceiling(Math.Max(forward.PeakToMedianDb, reverse.PeakToMedianDb) / 5) * 5 + 5);

        using var axis = new SKPaint { Color = Ink, StrokeWidth = 2, IsAntialias = true, Style = SKPaintStyle.Stroke };
        using var grid = new SKPaint { Color = Grid, StrokeWidth = 1, IsAntialias = true };
        using var label = CreateTextStyle(typeface, 17, Muted, false);
        using var heading = CreateTextStyle(typeface, 23, Ink, true);
        DrawText(canvas, "2-4千赫能量包络调制谱（正式周期擦碰规则）", rect.Left, rect.Top - 24, heading);

        for (double tick = yMinimum; tick <= yMaximum + 1e-9; tick += 5)
        {
            float y = MapY(tick, yMinimum, yMaximum, rect);
            canvas.DrawLine(rect.Left, y, rect.Right, y, grid);
            DrawText(canvas, tick.ToString("0", CultureInfo.InvariantCulture), rect.Left - 42, y + 6, label);
        }
        for (double frequency = 5; frequency <= 80 + 1e-9; frequency += 5)
        {
            float x = MapXRange(frequency, 5, 80, rect);
            canvas.DrawLine(x, rect.Top, x, rect.Bottom, grid);
            DrawText(canvas, frequency.ToString("0", CultureInfo.InvariantCulture), x - 8, rect.Bottom + 26, label);
        }
        canvas.DrawRect(rect, axis);

        using var threshold = new SKPaint
        {
            Color = Red,
            StrokeWidth = 3,
            IsAntialias = true,
            PathEffect = SKPathEffect.CreateDash(new[] { 14f, 9f }, 0)
        };
        float thresholdY = MapY(TransientRuleEvaluator.PeriodicPeakThresholdDb, yMinimum, yMaximum, rect);
        canvas.DrawLine(rect.Left, thresholdY, rect.Right, thresholdY, threshold);
        using var thresholdLabel = CreateTextStyle(typeface, 17, Red, true);
        DrawText(canvas, "峰强度阈值 27分贝", rect.Right - 190, thresholdY - 9, thresholdLabel);

        DrawSpectrumCurve(canvas, rect, forward.SpectrumFrequenciesHz, forward.SpectrumRelativeDb,
            5, 80, yMinimum, yMaximum, Teal, cancellationToken);
        DrawSpectrumCurve(canvas, rect, reverse.SpectrumFrequenciesHz, reverse.SpectrumRelativeDb,
            5, 80, yMinimum, yMaximum, Magenta, cancellationToken);

        float markerX = MapXRange(display.PeakFrequencyHz, 5, 80, rect);
        float markerY = MapY(display.PeakToMedianDb, yMinimum, yMaximum, rect);
        using var marker = new SKPaint { Color = Orange, StrokeWidth = 3, IsAntialias = true };
        canvas.DrawLine(markerX, rect.Top, markerX, rect.Bottom, marker);
        canvas.DrawCircle(markerX, markerY, 7, marker);

        using var forwardLegend = CreateTextStyle(typeface, 18, Teal, true);
        using var reverseLegend = CreateTextStyle(typeface, 18, Magenta, true);
        DrawText(canvas, "正转", rect.Left + 14, rect.Top + 28, forwardLegend);
        DrawText(canvas, "反转", rect.Left + 92, rect.Top + 28, reverseLegend);
        DrawText(canvas, "调制频率（赫兹）", rect.MidX - 68, rect.Bottom + 52, label);
        DrawVerticalLabel(canvas, typeface, "相对包络谱背景（分贝）", 35, rect.MidY + 80);
        DrawText(canvas,
            "同一转向还须满足：峰占比≥25%，相似周期性≥0.70，峰频率8-25赫兹；当前展示 " + display.Direction,
            rect.Left + 260,
            rect.Top + 28,
            label);
    }

    private static void DrawHighFrequencyShadowChart(
        SKCanvas canvas,
        SKTypeface typeface,
        SKRect rect,
        TransientRuleEvaluation evaluation,
        CancellationToken cancellationToken)
    {
        HighFrequencyShadowDirectionResult forward = evaluation.HighFrequencyShadow.Forward;
        HighFrequencyShadowDirectionResult reverse = evaluation.HighFrequencyShadow.Reverse;
        HighFrequencyShadowDirectionResult display = evaluation.HighFrequencyShadow.DisplayDirection;
        double yMinimum = -10;
        double yMaximum = Math.Max(40, Math.Ceiling(Math.Max(forward.TonalPeakDb, reverse.TonalPeakDb) / 5) * 5 + 5);

        using var axis = new SKPaint { Color = Ink, StrokeWidth = 2, IsAntialias = true, Style = SKPaintStyle.Stroke };
        using var grid = new SKPaint { Color = Grid, StrokeWidth = 1, IsAntialias = true };
        using var label = CreateTextStyle(typeface, 17, Muted, false);
        using var heading = CreateTextStyle(typeface, 23, Ink, true);
        DrawText(canvas, "6.5-16千赫全段平均线谱（影子运行，不参与NG判定）", rect.Left, rect.Top - 24, heading);

        for (double tick = yMinimum; tick <= yMaximum + 1e-9; tick += 5)
        {
            float y = MapY(tick, yMinimum, yMaximum, rect);
            canvas.DrawLine(rect.Left, y, rect.Right, y, grid);
            DrawText(canvas, tick.ToString("0", CultureInfo.InvariantCulture), rect.Left - 42, y + 6, label);
        }
        for (double frequency = 7000; frequency <= 16000 + 1e-9; frequency += 1000)
        {
            float x = MapXRange(frequency, 6500, 16000, rect);
            canvas.DrawLine(x, rect.Top, x, rect.Bottom, grid);
            DrawText(canvas, (frequency / 1000).ToString("0", CultureInfo.InvariantCulture), x - 8, rect.Bottom + 26, label);
        }
        canvas.DrawRect(rect, axis);

        using var threshold = new SKPaint
        {
            Color = Red,
            StrokeWidth = 3,
            IsAntialias = true,
            PathEffect = SKPathEffect.CreateDash(new[] { 14f, 9f }, 0)
        };
        float thresholdY = MapY(TransientRuleEvaluator.HighFrequencyShadowTonalThresholdDb, yMinimum, yMaximum, rect);
        canvas.DrawLine(rect.Left, thresholdY, rect.Right, thresholdY, threshold);
        using var thresholdLabel = CreateTextStyle(typeface, 17, Red, true);
        DrawText(canvas, "线谱阈值 34分贝", rect.Right - 170, thresholdY - 9, thresholdLabel);

        DrawSpectrumCurve(canvas, rect, forward.SpectrumFrequenciesHz, forward.SpectrumRelativeDb,
            6500, 16000, yMinimum, yMaximum, Teal, cancellationToken);
        DrawSpectrumCurve(canvas, rect, reverse.SpectrumFrequenciesHz, reverse.SpectrumRelativeDb,
            6500, 16000, yMinimum, yMaximum, Magenta, cancellationToken);

        float markerX = MapXRange(display.TonalPeakFrequencyHz, 6500, 16000, rect);
        float markerY = MapY(display.TonalPeakDb, yMinimum, yMaximum, rect);
        using var marker = new SKPaint { Color = Orange, StrokeWidth = 3, IsAntialias = true };
        canvas.DrawLine(markerX, rect.Top, markerX, rect.Bottom, marker);
        canvas.DrawCircle(markerX, markerY, 7, marker);

        using var forwardLegend = CreateTextStyle(typeface, 18, Teal, true);
        using var reverseLegend = CreateTextStyle(typeface, 18, Magenta, true);
        DrawText(canvas, "正转", rect.Left + 14, rect.Top + 28, forwardLegend);
        DrawText(canvas, "反转", rect.Left + 92, rect.Top + 28, reverseLegend);
        DrawText(canvas, "频率（千赫）", rect.MidX - 48, rect.Bottom + 52, label);
        DrawVerticalLabel(canvas, typeface, "相对频带中位值（分贝）", 35, rect.MidY + 80);
        DrawText(canvas,
            "同一转向还须满足：4-6.5千赫局部≥2.75分贝、2-4千赫整体≥3.00分贝；当前展示 " + display.Direction,
            rect.Left + 300,
            rect.Top + 28,
            label);
    }

    private static void DrawSpectrumCurve(
        SKCanvas canvas,
        SKRect rect,
        double[] frequencies,
        double[] values,
        double xMinimum,
        double xMaximum,
        double yMinimum,
        double yMaximum,
        SKColor color,
        CancellationToken cancellationToken)
    {
        using var line = new SKPaint { Color = color, StrokeWidth = 2.2f, IsAntialias = true, Style = SKPaintStyle.Stroke };
        using var path = new SKPath();
        bool started = false;
        for (int i = 0; i < frequencies.Length && i < values.Length; i++)
        {
            if ((i & 63) == 0)
                cancellationToken.ThrowIfCancellationRequested();
            if (frequencies[i] < xMinimum || frequencies[i] > xMaximum)
                continue;
            float x = MapXRange(frequencies[i], xMinimum, xMaximum, rect);
            float y = MapY(Math.Max(yMinimum, Math.Min(yMaximum, values[i])), yMinimum, yMaximum, rect);
            if (!started)
            {
                path.MoveTo(x, y);
                started = true;
            }
            else
            {
                path.LineTo(x, y);
            }
        }
        canvas.DrawPath(path, line);
    }

    private static void DrawCurve(
        SKCanvas canvas,
        SKRect rect,
        TransientRuleDirectionView direction,
        int branchIndex,
        double offsetSeconds,
        double totalDuration,
        double yMaximum,
        double thresholdDb,
        SKColor color,
        CancellationToken cancellationToken)
    {
        double[] curve = direction.BaseCurvesDb[branchIndex];
        double[] times = direction.FrameTimesSeconds;
        using var line = new SKPaint { Color = color, StrokeWidth = 2.2f, IsAntialias = true, Style = SKPaintStyle.Stroke };
        using var over = new SKPaint { Color = Orange.WithAlpha(105), StrokeWidth = 1.5f, IsAntialias = true };
        using var path = new SKPath();
        bool started = false;

        for (int i = 0; i < curve.Length && i < times.Length; i++)
        {
            if ((i & 127) == 0)
                cancellationToken.ThrowIfCancellationRequested();
            bool usable = times[i] - TransientRuleEvaluator.FftSamples / TransientRuleEvaluator.RequiredSampleRate / 2
                    >= TransientRuleEvaluator.EdgeExclusionSeconds - 1e-9
                && times[i] + TransientRuleEvaluator.FftSamples / TransientRuleEvaluator.RequiredSampleRate / 2
                    <= direction.DurationSeconds - TransientRuleEvaluator.EdgeExclusionSeconds + 1e-9;
            if (!usable)
                continue;

            double ratio = Math.Pow(10, curve[i] / 20);
            float x = MapX(offsetSeconds + times[i], totalDuration, rect);
            float y = MapY(Math.Min(yMaximum, ratio), 0, yMaximum, rect);
            if (!started)
            {
                path.MoveTo(x, y);
                started = true;
            }
            else
            {
                path.LineTo(x, y);
            }

            if (curve[i] >= thresholdDb)
                canvas.DrawLine(x, rect.Top, x, rect.Bottom, over);
        }
        canvas.DrawPath(path, line);
    }

    private static void DrawPeakMarker(
        SKCanvas canvas,
        SKRect rect,
        TransientRulePeak peak,
        double forwardDuration,
        double totalDuration,
        double yMaximum)
    {
        double offset = peak.Direction == "反转" ? forwardDuration : 0;
        float x = MapX(offset + peak.PeakSeconds, totalDuration, rect);
        float y = MapY(Math.Min(yMaximum, Math.Pow(10, peak.ScoreDb / 20)), 0, yMaximum, rect);
        using var marker = new SKPaint { Color = Orange, StrokeWidth = 3, IsAntialias = true };
        canvas.DrawLine(x, rect.Top, x, rect.Bottom, marker);
        canvas.DrawCircle(x, y, 7, marker);
    }

    private static void DrawSpectrogram(
        SKCanvas canvas,
        SKTypeface typeface,
        SKRect rect,
        TransientRuleEvaluation evaluation,
        CancellationToken cancellationToken)
    {
        using var heading = CreateTextStyle(typeface, 23, Ink, true);
        using var label = CreateTextStyle(typeface, 17, Muted, false);
        using var axis = new SKPaint { Color = Ink, StrokeWidth = 2, IsAntialias = true, Style = SKPaintStyle.Stroke };
        DrawText(canvas, "通道1相对同方向背景的时频图", rect.Left, rect.Top - 24, heading);

        int imageWidth = Math.Max(1, (int)Math.Round(rect.Width));
        int imageHeight = Math.Max(1, (int)Math.Round(rect.Height));
        using var heatmap = new SKBitmap(imageWidth, imageHeight, SKColorType.Bgra8888, SKAlphaType.Opaque);
        double totalDuration = evaluation.Forward.DurationSeconds + evaluation.Reverse.DurationSeconds;
        for (int x = 0; x < imageWidth; x++)
        {
            if ((x & 63) == 0)
                cancellationToken.ThrowIfCancellationRequested();
            double time = totalDuration * x / Math.Max(1, imageWidth - 1);
            bool reverse = time >= evaluation.Forward.DurationSeconds;
            TransientRuleDirectionView direction = reverse ? evaluation.Reverse : evaluation.Forward;
            double localTime = reverse ? time - evaluation.Forward.DurationSeconds : time;
            int frame = NearestIndex(direction.FrameTimesSeconds, localTime);
            for (int y = 0; y < imageHeight; y++)
            {
                double frequency = 16000.0 * (imageHeight - 1 - y) / Math.Max(1, imageHeight - 1);
                int frequencyIndex = NearestIndex(direction.SpectrogramFrequenciesHz, frequency);
                float value = direction.SpectrogramRelativeDb[frequencyIndex * direction.SpectrogramFrameCount + frame];
                heatmap.SetPixel(x, y, MapHeatColor(value));
            }
        }
        canvas.DrawBitmap(heatmap, rect);
        canvas.DrawRect(rect, axis);

        using var divider = new SKPaint
        {
            Color = new SKColor(40, 45, 55),
            StrokeWidth = 2,
            PathEffect = SKPathEffect.CreateDash(new[] { 6f, 6f }, 0)
        };
        float dividerX = MapX(evaluation.Forward.DurationSeconds, totalDuration, rect);
        canvas.DrawLine(dividerX, rect.Top, dividerX, rect.Bottom, divider);

        for (int khz = 0; khz <= 16; khz += 2)
        {
            float y = rect.Bottom - rect.Height * khz / 16f;
            DrawText(canvas, khz.ToString(CultureInfo.InvariantCulture), rect.Left - 36, y + 6, label);
        }
        DrawVerticalLabel(canvas, typeface, "频率（kHz）", 35, rect.MidY + 52);

        TransientRulePeak? timePeak = null;
        if (evaluation.DisplayHighFrequencyShadow)
            timePeak = evaluation.HighFrequencyShadow.DisplayDirection.GlobalPeak;
        else if (!evaluation.DisplayPeriodicRule)
            timePeak = evaluation.DisplayBranchResult.BasePeak;
        if (timePeak != null)
        {
            double offset = timePeak.Direction == "反转" ? evaluation.Forward.DurationSeconds : 0;
            float markerX = MapX(offset + timePeak.PeakSeconds, totalDuration, rect);
            using var marker = new SKPaint { Color = Orange, StrokeWidth = 3, IsAntialias = true };
            canvas.DrawLine(markerX, rect.Top, markerX, rect.Bottom, marker);
        }

        var colorBarRect = new SKRect(rect.Right + 25, rect.Top, rect.Right + 49, rect.Bottom);
        using var colorBar = new SKBitmap(24, imageHeight, SKColorType.Bgra8888, SKAlphaType.Opaque);
        for (int y = 0; y < imageHeight; y++)
        {
            float value = (float)(TransientRuleEvaluator.SpectrogramMaximumDb
                - (TransientRuleEvaluator.SpectrogramMaximumDb - TransientRuleEvaluator.SpectrogramMinimumDb)
                * y / Math.Max(1, imageHeight - 1));
            SKColor color = MapHeatColor(value);
            for (int x = 0; x < 24; x++)
                colorBar.SetPixel(x, y, color);
        }
        canvas.DrawBitmap(colorBar, colorBarRect);
        canvas.DrawRect(colorBarRect, axis);
        DrawText(canvas, "18", colorBarRect.Right + 7, colorBarRect.Top + 8, label);
        DrawText(canvas, "-12", colorBarRect.Right + 7, colorBarRect.Bottom, label);
        DrawText(canvas, "dB", colorBarRect.Right + 7, colorBarRect.MidY + 6, label);
    }

    private static void DrawFooter(
        SKCanvas canvas,
        SKTypeface typeface,
        string forwardFileName,
        string reverseFileName,
        TransientRuleEvaluation evaluation)
    {
        using var file = CreateTextStyle(typeface, 15, Muted, false);
        DrawFittedText(canvas, "正转：" + Path.GetFileName(forwardFileName), 105, 558, Width - 210, file, 11);
        DrawFittedText(canvas, "反转：" + Path.GetFileName(reverseFileName), 105, 583, Width - 210, file, 11);
        using var note = CreateTextStyle(typeface, 14, Muted, false);
        string noteText = evaluation.DisplayPeriodicRule
            ? "红色虚线为周期峰强度阈值；峰占比、相似周期性和频率条件必须在同一转向内同时满足。"
            : evaluation.DisplayHighFrequencyShadow
                ? "红色虚线为高频线谱阈值；该分支当前仅影子记录，不改变最终判定，数据仍继续进入模型。"
                : "橙线为所展示分支的基础峰值；红色虚线为基础阈值。最终NG还必须满足标题中的整组附加条件。";
        DrawText(canvas, noteText, 105, 625, note);
    }

    private static string LocalizeUnits(string text)
    {
        return (text ?? string.Empty)
            .Replace("kHz", "千赫", StringComparison.OrdinalIgnoreCase)
            .Replace("Hz", "赫兹", StringComparison.OrdinalIgnoreCase)
            .Replace("dB", "分贝", StringComparison.OrdinalIgnoreCase)
            .Replace("RMS", "均方根", StringComparison.OrdinalIgnoreCase);
    }

    private static double MaxRatio(TransientRuleDirectionView direction, int branchIndex)
    {
        double maximum = 0;
        foreach (double value in direction.BaseCurvesDb[branchIndex])
            maximum = Math.Max(maximum, Math.Pow(10, value / 20));
        return maximum;
    }

    private static int NearestIndex(double[] values, double target)
    {
        if (values.Length <= 1)
            return 0;
        int low = 0;
        int high = values.Length - 1;
        while (low < high)
        {
            int middle = (low + high) / 2;
            if (values[middle] < target)
                low = middle + 1;
            else
                high = middle;
        }
        if (low > 0 && Math.Abs(values[low - 1] - target) <= Math.Abs(values[low] - target))
            return low - 1;
        return low;
    }

    private static SKColor MapHeatColor(float value)
    {
        double normalized = (value - TransientRuleEvaluator.SpectrogramMinimumDb)
            / (TransientRuleEvaluator.SpectrogramMaximumDb - TransientRuleEvaluator.SpectrogramMinimumDb);
        normalized = Math.Max(0, Math.Min(1, normalized));
        if (normalized < 0.5)
            return Interpolate(new SKColor(33, 102, 172), SKColors.White, normalized * 2);
        return Interpolate(SKColors.White, new SKColor(178, 24, 43), (normalized - 0.5) * 2);
    }

    private static SKColor Interpolate(SKColor start, SKColor end, double amount)
    {
        byte Mix(byte a, byte b) => (byte)Math.Round(a + (b - a) * amount);
        return new SKColor(Mix(start.Red, end.Red), Mix(start.Green, end.Green), Mix(start.Blue, end.Blue));
    }

    private static float MapX(double value, double maximum, SKRect rect)
    {
        return rect.Left + (float)(value / Math.Max(1e-12, maximum) * rect.Width);
    }

    private static float MapXRange(double value, double minimum, double maximum, SKRect rect)
    {
        double normalized = (value - minimum) / Math.Max(1e-12, maximum - minimum);
        return rect.Left + (float)(normalized * rect.Width);
    }

    private static float MapY(double value, double minimum, double maximum, SKRect rect)
    {
        double normalized = (value - minimum) / Math.Max(1e-12, maximum - minimum);
        return rect.Bottom - (float)(normalized * rect.Height);
    }

    private static TextStyle CreateTextStyle(SKTypeface typeface, float size, SKColor color, bool bold)
    {
        SKTypeface selected = bold
            ? SKTypeface.FromFamilyName(typeface.FamilyName, SKFontStyle.Bold) ?? typeface
            : typeface;
        return new TextStyle(selected, size, color, !ReferenceEquals(selected, typeface));
    }

    private static void DrawText(SKCanvas canvas, string text, float x, float y, TextStyle style)
    {
        canvas.DrawText(text, x, y, style.Font, style.Paint);
    }

    private static void DrawFittedText(SKCanvas canvas, string text, float x, float y, float width, TextStyle style, float minimumSize)
    {
        float original = style.Font.Size;
        while (style.Font.Size > minimumSize && style.Font.MeasureText(text, style.Paint) > width)
            style.Font.Size -= 1;
        string value = text;
        if (style.Font.MeasureText(value, style.Paint) > width)
        {
            while (value.Length > 3 && style.Font.MeasureText(value + "...", style.Paint) > width)
                value = value.Substring(0, value.Length - 1);
            value += "...";
        }
        DrawText(canvas, value, x, y, style);
        style.Font.Size = original;
    }

    private static void DrawVerticalLabel(SKCanvas canvas, SKTypeface typeface, string text, float x, float centerY)
    {
        using var style = CreateTextStyle(typeface, 17, Muted, false);
        canvas.Save();
        canvas.RotateDegrees(-90, x, centerY);
        DrawText(canvas, text, x - style.Font.MeasureText(text, style.Paint) / 2, centerY, style);
        canvas.Restore();
    }

    private sealed class TextStyle : IDisposable
    {
        private readonly bool _ownsTypeface;

        public TextStyle(SKTypeface typeface, float size, SKColor color, bool ownsTypeface)
        {
            Typeface = typeface;
            Font = new SKFont(typeface, size);
            Paint = new SKPaint { Color = color, IsAntialias = true };
            _ownsTypeface = ownsTypeface;
        }

        public SKTypeface Typeface { get; }
        public SKFont Font { get; }
        public SKPaint Paint { get; }

        public void Dispose()
        {
            Font.Dispose();
            Paint.Dispose();
            if (_ownsTypeface)
                Typeface.Dispose();
        }
    }
}
