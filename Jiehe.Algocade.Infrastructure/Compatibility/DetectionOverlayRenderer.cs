using Jiehe.Algocade.Core.Models;
using SkiaSharp;

namespace Jiehe.Algocade.Infrastructure.Compatibility;

public static class DetectionOverlayRenderer
{
    public static void Write(string originalPath, string outputPath, DetectionReview review)
    {
        using var bitmap = SKBitmap.Decode(originalPath) ?? throw new InvalidDataException("目标检测原图无法解码。");
        using var canvas = new SKCanvas(bitmap);
        using var paint = new SKPaint { Color = SKColors.Red, Style = SKPaintStyle.Stroke, StrokeWidth = 2, IsAntialias = false };
        foreach (var box in review.DisplayBoxes)
        {
            float left = Math.Clamp((float)(box.X1 * bitmap.Width), 1, Math.Max(1, bitmap.Width - 1));
            float right = Math.Clamp((float)(box.X2 * bitmap.Width), 1, Math.Max(1, bitmap.Width - 1));
            float top = Math.Clamp((float)(box.Y1 * bitmap.Height), 1, Math.Max(1, bitmap.Height - 1));
            float bottom = Math.Clamp((float)(box.Y2 * bitmap.Height), 1, Math.Max(1, bitmap.Height - 1));
            canvas.DrawRect(new SKRect(left, top, right, bottom), paint);
        }
        using var encoded = bitmap.Encode(SKEncodedImageFormat.Png, 100) ?? throw new IOException("目标检测重绘PNG编码失败。");
        using var output = new FileStream(outputPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        encoded.SaveTo(output); output.Flush(true);
    }
}
