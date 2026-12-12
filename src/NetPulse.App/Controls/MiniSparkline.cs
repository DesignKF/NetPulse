using System.Windows;
using System.Windows.Media;

namespace NetPulse.App.Controls;

public sealed class MiniSparkline : FrameworkElement
{
    public static readonly DependencyProperty ValuesProperty = DependencyProperty.Register(
        nameof(Values),
        typeof(IReadOnlyList<long>),
        typeof(MiniSparkline),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty StrokeColorProperty = DependencyProperty.Register(
        nameof(StrokeColor),
        typeof(Color),
        typeof(MiniSparkline),
        new FrameworkPropertyMetadata(Color.FromRgb(56, 189, 248), FrameworkPropertyMetadataOptions.AffectsRender));

    public IReadOnlyList<long>? Values
    {
        get => (IReadOnlyList<long>?)GetValue(ValuesProperty);
        set => SetValue(ValuesProperty, value);
    }

    public Color StrokeColor
    {
        get => (Color)GetValue(StrokeColorProperty);
        set => SetValue(StrokeColorProperty, value);
    }

    public MiniSparkline()
    {
        ClipToBounds = true;
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);

        var values = Values;
        if (values is null || values.Count < 2 || ActualWidth < 8 || ActualHeight < 4)
        {
            return;
        }

        double max = Math.Max(values.Max(), 1024L);
        double w = ActualWidth;
        double h = ActualHeight - 2;
        int n = values.Count;

        var strokeGeo = new StreamGeometry();
        var fillGeo = new StreamGeometry();

        using (var sctx = strokeGeo.Open())
        using (var fctx = fillGeo.Open())
        {
            for (int i = 0; i < n; i++)
            {
                double x = (double)i / (n - 1) * w;
                double y = 1 + h - Math.Clamp(values[i] / max, 0, 1) * h;
                var pt = new Point(x, y);

                if (i == 0)
                {
                    sctx.BeginFigure(pt, false, false);
                    fctx.BeginFigure(new Point(x, h + 1), true, true);
                    fctx.LineTo(pt, false, false);
                }
                else
                {
                    sctx.LineTo(pt, true, true);
                    fctx.LineTo(pt, false, false);
                }
            }

            fctx.LineTo(new Point(w, h + 1), false, false);
        }

        strokeGeo.Freeze();
        fillGeo.Freeze();

        var fillBrush = new LinearGradientBrush(
            Color.FromArgb(64, StrokeColor.R, StrokeColor.G, StrokeColor.B),
            Color.FromArgb(0, StrokeColor.R, StrokeColor.G, StrokeColor.B),
            new Point(0, 0),
            new Point(0, 1));
        fillBrush.Freeze();

        var pen = new Pen(new SolidColorBrush(StrokeColor), 1.5);
        pen.Freeze();

        dc.DrawGeometry(fillBrush, null, fillGeo);
        dc.DrawGeometry(null, pen, strokeGeo);
    }
}
