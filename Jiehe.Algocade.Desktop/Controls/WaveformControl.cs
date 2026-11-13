using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Jiehe.Algocade.Core.Services;

namespace Jiehe.Algocade.Desktop.Controls;

public sealed class WaveformControl : Control
{
    public static readonly StyledProperty<double[]> SamplesProperty = AvaloniaProperty.Register<WaveformControl, double[]>(nameof(Samples), []);
    public double[] Samples { get => GetValue(SamplesProperty); set => SetValue(SamplesProperty, value); }
    public static readonly StyledProperty<double> RangeProperty=AvaloniaProperty.Register<WaveformControl,double>(nameof(Range),5);
    public double Range { get=>GetValue(RangeProperty);set=>SetValue(RangeProperty,value); }
    public static readonly StyledProperty<double> DurationSecondsProperty=AvaloniaProperty.Register<WaveformControl,double>(nameof(DurationSeconds),0);
    public double DurationSeconds {get=>GetValue(DurationSecondsProperty);set=>SetValue(DurationSecondsProperty,value);}
    static WaveformControl() => AffectsRender<WaveformControl>(SamplesProperty,RangeProperty,DurationSecondsProperty);
    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var rect = new Rect(Bounds.Size); context.FillRectangle(new SolidColorBrush(Color.Parse("#EEF2F6")), rect);
        var grid = new Pen(new SolidColorBrush(Color.Parse("#CCD4DF")), 1);
        for (int i = 1; i < 6; i++) context.DrawLine(grid, new Point(i * rect.Width / 6, 0), new Point(i * rect.Width / 6, rect.Height));
        for (int i = 1; i < 4; i++) context.DrawLine(grid, new Point(0, i * rect.Height / 4), new Point(rect.Width, i * rect.Height / 4));
        var samples = Samples;
        if (samples.Length < 2) return;
        double fraction=double.IsFinite(DurationSeconds)?Math.Clamp(DurationSeconds/LiveWaveformPreview.WindowSeconds,0,1):0;
        if(fraction==0)return;
        var geometry = new StreamGeometry();
        using (var path = geometry.Open())
        {
            for (int i = 0; i < samples.Length; i++)
            {
                double range=double.IsFinite(Range)&&Range>0?Range:5;
                var point = new Point(i * rect.Width * fraction / (samples.Length - 1), rect.Height / 2 - Math.Clamp(samples[i]/range,-1,1) * rect.Height/2);
                if (i == 0) path.BeginFigure(point, false); else path.LineTo(point);
            }
            path.EndFigure(false);
        }
        context.DrawGeometry(null, new Pen(Brushes.DodgerBlue, 1), geometry);
    }
}
