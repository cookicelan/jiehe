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
        // This direction's HOST verdict, including the count rule; independent of the motor's combined verdict.
        string verdict=review.Passed?"OK":"NG";
        float size=Math.Clamp(bitmap.Height*.10f,10,28),margin=Math.Min(6,bitmap.Width*.02f),padding=size*.3f;
        using var face=SKTypeface.FromFamilyName("Arial",SKFontStyle.Bold);
        using var font=new SKFont(face,size);
        using var text=new SKPaint{Color=SKColors.White,IsAntialias=true};
        using var background=new SKPaint{Color=review.Passed?SKColors.ForestGreen:SKColors.Red,IsAntialias=false};
        float textWidth=font.MeasureText(verdict,out var bounds,text);
        float badgeWidth=textWidth+padding*2,badgeHeight=size+padding*2;
        float x=Math.Max(0,bitmap.Width-margin-badgeWidth),y=margin;
        canvas.DrawRect(x,y,badgeWidth,badgeHeight,background);
        canvas.DrawText(verdict,x+padding,y+(badgeHeight-bounds.Height)/2-bounds.Top,font,text);
        using var encoded = bitmap.Encode(SKEncodedImageFormat.Png, 100) ?? throw new IOException("目标检测重绘PNG编码失败。");
        using var output = new FileStream(outputPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        encoded.SaveTo(output); output.Flush(true);
    }
}
