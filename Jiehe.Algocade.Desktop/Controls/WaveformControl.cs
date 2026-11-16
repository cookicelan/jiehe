using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Jiehe.Algocade.Desktop.Controls;

public sealed class WaveformControl : Control
{
    public static readonly StyledProperty<double[]> SamplesProperty = AvaloniaProperty.Register<WaveformControl, double[]>(nameof(Samples), []);
    public double[] Samples { get => GetValue(SamplesProperty); set => SetValue(SamplesProperty, value); }
    static WaveformControl() => AffectsRender<WaveformControl>(SamplesProperty);
    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var rect = new Rect(Bounds.Size); context.FillRectangle(new SolidColorBrush(Color.Parse("#EEF2F6")), rect);
        var grid = new Pen(new SolidColorBrush(Color.Parse("#CCD4DF")), 1);
        for (int i = 1; i < 8; i++) context.DrawLine(grid, new Point(i * rect.Width / 8, 0), new Point(i * rect.Width / 8, rect.Height));
        for (int i = 1; i < 4; i++) context.DrawLine(grid, new Point(0, i * rect.Height / 4), new Point(rect.Width, i * rect.Height / 4));
        var samples = Samples;
        if (samples.Length < 2) return;
        var geometry = new StreamGeometry();
        using (var path = geometry.Open())
        {
            for (int i = 0; i < samples.Length; i++)
            {
                var point = new Point(i * rect.Width / (samples.Length - 1), rect.Height / 2 - Math.Clamp(samples[i], -5, 5) / 10 * rect.Height);
                if (i == 0) path.BeginFigure(point, false); else path.LineTo(point);
            }
            path.EndFigure(false);
        }
        context.DrawGeometry(null, new Pen(Brushes.DodgerBlue, 1), geometry);
    }
}
