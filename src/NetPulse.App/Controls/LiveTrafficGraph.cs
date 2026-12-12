using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using NetPulse.App.Services;
using NetPulse.Core.Models;
using NetPulse.Core.Services;

namespace NetPulse.App.Controls;

public sealed class LiveTrafficGraph : FrameworkElement
{
    public static readonly DependencyProperty SamplesProperty = DependencyProperty.Register(
        nameof(Samples),
        typeof(IReadOnlyList<TrafficSample>),
        typeof(LiveTrafficGraph),
        new FrameworkPropertyMetadata(null, OnDataPropertyChanged));

    public static readonly DependencyProperty SpeedUnitProperty = DependencyProperty.Register(
        nameof(SpeedUnit),
        typeof(SpeedDisplayUnit),
        typeof(LiveTrafficGraph),
        new FrameworkPropertyMetadata(SpeedDisplayUnit.BytesPerSecond, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ShowDownloadProperty = DependencyProperty.Register(
        nameof(ShowDownload),
        typeof(bool),
        typeof(LiveTrafficGraph),
        new FrameworkPropertyMetadata(true, OnDataPropertyChanged));

    public static readonly DependencyProperty ShowUploadProperty = DependencyProperty.Register(
        nameof(ShowUpload),
        typeof(bool),
        typeof(LiveTrafficGraph),
        new FrameworkPropertyMetadata(true, OnDataPropertyChanged));

    public static readonly DependencyProperty MaxPointsProperty = DependencyProperty.Register(
        nameof(MaxPoints),
        typeof(int),
        typeof(LiveTrafficGraph),
        new FrameworkPropertyMetadata(60, FrameworkPropertyMetadataOptions.AffectsRender));

    private static readonly Color DownloadColor = Color.FromRgb(56, 189, 248);  // #38BDF8
    private static readonly Color UploadColor = Color.FromRgb(167, 139, 250);   // #A78BFA

    private Point? _mousePos;
    private double _animatedMaxY = 1024.0;
    private double _targetMaxY = 1024.0;
    private double _maxYVelocity;
    private bool _hasInitializedScale;
    private TimeSpan? _lastRenderTime;
    private bool _isRenderingHooked;

    public IReadOnlyList<TrafficSample>? Samples
    {
        get => (IReadOnlyList<TrafficSample>?)GetValue(SamplesProperty);
        set => SetValue(SamplesProperty, value);
    }

    public SpeedDisplayUnit SpeedUnit
    {
        get => (SpeedDisplayUnit)GetValue(SpeedUnitProperty);
        set => SetValue(SpeedUnitProperty, value);
    }

    public bool ShowDownload
    {
        get => (bool)GetValue(ShowDownloadProperty);
        set => SetValue(ShowDownloadProperty, value);
    }

    public bool ShowUpload
    {
        get => (bool)GetValue(ShowUploadProperty);
        set => SetValue(ShowUploadProperty, value);
    }

    public int MaxPoints
    {
        get => (int)GetValue(MaxPointsProperty);
        set => SetValue(MaxPointsProperty, value);
    }

    public LiveTrafficGraph()
    {
        ClipToBounds = true;
        SnapsToDevicePixels = true;

        Unloaded += (_, _) => DetachRendering();
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible)
            {
                DetachRendering();
            }
            else if (_hasInitializedScale && !IsScaleSettled() && FluentMotion.ShouldAnimate)
            {
                AttachRendering();
            }
        };
    }

    private static void OnDataPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is LiveTrafficGraph graph)
        {
            graph.UpdateTargetScale();
            graph.InvalidateVisual();
        }
    }

    private void UpdateTargetScale()
    {
        var samples = Samples ?? Array.Empty<TrafficSample>();
        long rawMax = 0;
        foreach (var s in samples)
        {
            if (ShowDownload && s.DownloadBytesPerSec > rawMax) rawMax = s.DownloadBytesPerSec;
            if (ShowUpload && s.UploadBytesPerSec > rawMax) rawMax = s.UploadBytesPerSec;
        }

        double ceiling = ComputeNiceCeiling(Math.Max(rawMax, 1024));
        if (!_hasInitializedScale)
        {
            _animatedMaxY = ceiling;
            _targetMaxY = ceiling;
            _maxYVelocity = 0;
            _hasInitializedScale = true;
            return;
        }

        _targetMaxY = ceiling;

        if (!FluentMotion.ShouldAnimate || !IsVisible || !IsLoaded)
        {
            _animatedMaxY = ceiling;
            _maxYVelocity = 0;
            DetachRendering();
            return;
        }

        if (!IsScaleSettled())
        {
            AttachRendering();
        }
    }

    private bool IsScaleSettled()
    {
        double tolY = Math.Max(4.0, _targetMaxY * 0.002);
        double tolV = Math.Max(4.0, _targetMaxY * 0.01);
        return Math.Abs(_targetMaxY - _animatedMaxY) <= tolY && Math.Abs(_maxYVelocity) <= tolV;
    }

    private void AttachRendering()
    {
        if (_isRenderingHooked)
        {
            return;
        }
        _isRenderingHooked = true;
        _lastRenderTime = null;
        CompositionTarget.Rendering += OnCompositionRendering;
    }

    private void DetachRendering()
    {
        if (!_isRenderingHooked)
        {
            return;
        }
        _isRenderingHooked = false;
        _lastRenderTime = null;
        CompositionTarget.Rendering -= OnCompositionRendering;
    }

    private void OnCompositionRendering(object? sender, EventArgs e)
    {
        if (!FluentMotion.ShouldAnimate || !IsVisible || !IsLoaded)
        {
            _animatedMaxY = _targetMaxY;
            _maxYVelocity = 0;
            DetachRendering();
            InvalidateVisual();
            return;
        }

        double dt = 1.0 / 60.0;
        if (e is RenderingEventArgs rea)
        {
            if (_lastRenderTime is null)
            {
                _lastRenderTime = rea.RenderingTime;
                return;
            }
            dt = Math.Clamp((rea.RenderingTime - _lastRenderTime.Value).TotalSeconds, 0.001, 0.05);
            _lastRenderTime = rea.RenderingTime;
        }

        // Gentle slightly underdamped spring for smooth organic Y-axis scaling
        double displacement = _animatedMaxY - _targetMaxY;
        double accel = (-140.0 * displacement) - (18.0 * _maxYVelocity);
        _maxYVelocity += accel * dt;
        _animatedMaxY = Math.Max(1024.0, _animatedMaxY + _maxYVelocity * dt);

        if (IsScaleSettled())
        {
            _animatedMaxY = _targetMaxY;
            _maxYVelocity = 0;
            DetachRendering();
        }

        InvalidateVisual();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        _mousePos = e.GetPosition(this);
        InvalidateVisual();
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        _mousePos = null;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);

        var width = ActualWidth;
        var height = ActualHeight;
        if (width < 80 || height < 60)
        {
            return;
        }

        // Transparent hit-test backdrop
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, width, height));

        const double leftMargin = 72;
        const double rightMargin = 14;
        const double topMargin = 14;
        const double bottomMargin = 26;

        var plotRect = new Rect(
            leftMargin,
            topMargin,
            Math.Max(10, width - leftMargin - rightMargin),
            Math.Max(10, height - topMargin - bottomMargin));

        var primaryTextBrush = ResolveBrush("TextFillColorPrimaryBrush", Brushes.White);
        var secondaryTextBrush = ResolveBrush("TextFillColorSecondaryBrush", new SolidColorBrush(Color.FromRgb(148, 163, 184)));
        var gridColor = ResolveColor("ControlStrokeColorDefaultBrush", Color.FromArgb(40, 148, 163, 184));
        var gridPen = new Pen(new SolidColorBrush(Color.FromArgb(38, gridColor.R, gridColor.G, gridColor.B)), 1);
        gridPen.Freeze();

        var samples = Samples ?? Array.Empty<TrafficSample>();
        int capacity = Math.Max(10, MaxPoints);

        // Compute Y scale (use spring-smoothed Y ceiling when initialized)
        if (!_hasInitializedScale)
        {
            long rawMax = 0;
            foreach (var s in samples)
            {
                if (ShowDownload && s.DownloadBytesPerSec > rawMax) rawMax = s.DownloadBytesPerSec;
                if (ShowUpload && s.UploadBytesPerSec > rawMax) rawMax = s.UploadBytesPerSec;
            }
            double initial = ComputeNiceCeiling(Math.Max(rawMax, 1024));
            _animatedMaxY = initial;
            _targetMaxY = initial;
            _hasInitializedScale = true;
        }
        double maxY = Math.Max(1024.0, _animatedMaxY);

        var typeface = new Typeface("Segoe UI");
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;

        // Horizontal grid lines + Y-axis labels
        const int gridSteps = 4;
        for (int i = 0; i <= gridSteps; i++)
        {
            double frac = (double)i / gridSteps;
            double y = plotRect.Bottom - frac * plotRect.Height;
            dc.DrawLine(gridPen, new Point(plotRect.Left, y), new Point(plotRect.Right, y));

            long bps = (long)(maxY * frac);
            var labelText = ByteFormatter.FormatSpeed(bps, SpeedUnit);
            var ft = new FormattedText(labelText, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, 10.5, secondaryTextBrush, dpi);
            dc.DrawText(ft, new Point(Math.Max(2, plotRect.Left - ft.Width - 8), y - ft.Height / 2.0));
        }

        if (samples.Count == 0)
        {
            var emptyText = new FormattedText(
                "Waiting for network telemetry...",
                CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                typeface,
                12.5,
                secondaryTextBrush,
                dpi);
            dc.DrawText(
                emptyText,
                new Point(plotRect.Left + (plotRect.Width - emptyText.Width) / 2.0,
                          plotRect.Top + (plotRect.Height - emptyText.Height) / 2.0));
            return;
        }

        int count = Math.Min(samples.Count, capacity);
        int startIndex = samples.Count - count;
        int slots = Math.Max(capacity - 1, 1);

        var dlPoints = new List<Point>(count);
        var ulPoints = new List<Point>(count);

        for (int i = 0; i < count; i++)
        {
            var s = samples[startIndex + i];
            // Right-align live samples as buffer fills
            int slotPos = (capacity - count) + i;
            double x = plotRect.Left + ((double)slotPos / slots) * plotRect.Width;

            double dlY = plotRect.Bottom - Math.Clamp(s.DownloadBytesPerSec / maxY, 0, 1) * plotRect.Height;
            double ulY = plotRect.Bottom - Math.Clamp(s.UploadBytesPerSec / maxY, 0, 1) * plotRect.Height;

            dlPoints.Add(new Point(x, dlY));
            ulPoints.Add(new Point(x, ulY));
        }

        // Time axis labels (start, mid, now)
        DrawTimeLabel(dc, samples[startIndex].TimestampUtc.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture),
            dlPoints[0].X, plotRect.Bottom + 6, typeface, secondaryTextBrush, dpi, alignRight: false);
        if (count > 6)
        {
            var midIdx = count / 2;
            DrawTimeLabel(dc, samples[startIndex + midIdx].TimestampUtc.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture),
                dlPoints[midIdx].X, plotRect.Bottom + 6, typeface, secondaryTextBrush, dpi, alignRight: false, center: true);
        }
        DrawTimeLabel(dc, "Now", plotRect.Right, plotRect.Bottom + 6, typeface, secondaryTextBrush, dpi, alignRight: true);

        // Draw series inside plot clip
        dc.PushClip(new RectangleGeometry(new Rect(plotRect.Left - 2, plotRect.Top - 6, plotRect.Width + 10, plotRect.Height + 10)));
        try
        {
            if (ShowDownload && dlPoints.Count >= 1)
            {
                DrawSeries(dc, dlPoints, plotRect.Bottom, DownloadColor);
                if (dlPoints.Count >= 2)
                {
                    DrawEndpointDot(dc, dlPoints[^1], DownloadColor);
                }
            }

            if (ShowUpload && ulPoints.Count >= 1)
            {
                DrawSeries(dc, ulPoints, plotRect.Bottom, UploadColor);
                if (ulPoints.Count >= 2)
                {
                    DrawEndpointDot(dc, ulPoints[^1], UploadColor);
                }
            }
        }
        finally
        {
            dc.Pop();
        }

        // Hover crosshair and tooltip
        if (_mousePos is { } mp && plotRect.Contains(mp) && dlPoints.Count > 0)
        {
            int closestIdx = 0;
            double bestDist = double.MaxValue;
            for (int i = 0; i < dlPoints.Count; i++)
            {
                double dist = Math.Abs(dlPoints[i].X - mp.X);
                if (dist < bestDist)
                {
                    bestDist = dist;
                    closestIdx = i;
                }
            }

            var hoveredSample = samples[startIndex + closestIdx];
            double hx = dlPoints[closestIdx].X;

            var crosshairPen = new Pen(new SolidColorBrush(Color.FromArgb(140, 148, 163, 184)), 1)
            {
                DashStyle = DashStyles.Dash
            };
            crosshairPen.Freeze();
            dc.DrawLine(crosshairPen, new Point(hx, plotRect.Top), new Point(hx, plotRect.Bottom));

            if (ShowDownload)
            {
                DrawMarker(dc, dlPoints[closestIdx], DownloadColor);
            }
            if (ShowUpload)
            {
                DrawMarker(dc, ulPoints[closestIdx], UploadColor);
            }

            DrawTooltip(dc, plotRect, hx, mp.Y, hoveredSample, typeface, primaryTextBrush, secondaryTextBrush, dpi);
        }
    }

    private static void DrawEndpointDot(DrawingContext dc, Point center, Color color)
    {
        var halo = new SolidColorBrush(Color.FromArgb(55, color.R, color.G, color.B));
        var solid = new SolidColorBrush(color);
        halo.Freeze();
        solid.Freeze();

        dc.DrawEllipse(halo, null, center, 5.5, 5.5);
        dc.DrawEllipse(solid, null, center, 3.0, 3.0);
    }

    private static void DrawSeries(DrawingContext dc, List<Point> points, double baselineY, Color color)
    {
        if (points.Count == 1)
        {
            var b = new SolidColorBrush(color);
            b.Freeze();
            dc.DrawEllipse(b, null, points[0], 3, 3);
            return;
        }

        var strokeGeo = BuildSmoothCurveGeometry(points, closeToBaseline: false, baselineY);
        var fillGeo = BuildSmoothCurveGeometry(points, closeToBaseline: true, baselineY);

        var fillBrush = new LinearGradientBrush(
            Color.FromArgb(72, color.R, color.G, color.B),
            Color.FromArgb(4, color.R, color.G, color.B),
            new Point(0, 0),
            new Point(0, 1));
        fillBrush.Freeze();

        var strokePen = new Pen(new SolidColorBrush(color), 2.2)
        {
            LineJoin = PenLineJoin.Round,
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round
        };
        strokePen.Freeze();

        dc.DrawGeometry(fillBrush, null, fillGeo);
        dc.DrawGeometry(null, strokePen, strokeGeo);
    }

    private static StreamGeometry BuildSmoothCurveGeometry(List<Point> points, bool closeToBaseline, double baselineY)
    {
        var geometry = new StreamGeometry();
        using var ctx = geometry.Open();

        if (closeToBaseline)
        {
            ctx.BeginFigure(new Point(points[0].X, baselineY), isFilled: true, isClosed: true);
            ctx.LineTo(points[0], isStroked: false, isSmoothJoin: false);
        }
        else
        {
            ctx.BeginFigure(points[0], isFilled: false, isClosed: false);
        }

        for (int i = 0; i < points.Count - 1; i++)
        {
            var p0 = i > 0 ? points[i - 1] : points[i];
            var p1 = points[i];
            var p2 = points[i + 1];
            var p3 = i + 2 < points.Count ? points[i + 2] : points[i + 1];

            // Catmull-Rom to cubic Bezier control points (clamped to baseline so area never dips below 0)
            double c1x = p1.X + (p2.X - p0.X) / 6.0;
            double c1y = Math.Min(baselineY, p1.Y + (p2.Y - p0.Y) / 6.0);
            double c2x = p2.X - (p3.X - p1.X) / 6.0;
            double c2y = Math.Min(baselineY, p2.Y - (p3.Y - p1.Y) / 6.0);

            ctx.BezierTo(new Point(c1x, c1y), new Point(c2x, c2y), p2, isStroked: true, isSmoothJoin: true);
        }

        if (closeToBaseline)
        {
            ctx.LineTo(new Point(points[^1].X, baselineY), isStroked: false, isSmoothJoin: false);
        }

        geometry.Freeze();
        return geometry;
    }

    private static void DrawMarker(DrawingContext dc, Point center, Color color)
    {
        var glow = new SolidColorBrush(Color.FromArgb(80, color.R, color.G, color.B));
        var solid = new SolidColorBrush(color);
        var ring = new Pen(Brushes.White, 1.5);
        glow.Freeze();
        solid.Freeze();
        ring.Freeze();

        dc.DrawEllipse(glow, null, center, 7, 7);
        dc.DrawEllipse(solid, ring, center, 4, 4);
    }

    private void DrawTooltip(
        DrawingContext dc,
        Rect plotRect,
        double hx,
        double hy,
        TrafficSample sample,
        Typeface typeface,
        Brush primaryText,
        Brush secondaryText,
        double dpi)
    {
        var timeLine = sample.TimestampUtc.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        var dlLine = $"Down: {ByteFormatter.FormatSpeed(sample.DownloadBytesPerSec, SpeedUnit)}";
        var ulLine = $"Up:   {ByteFormatter.FormatSpeed(sample.UploadBytesPerSec, SpeedUnit)}";

        var ftTime = new FormattedText(timeLine, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, 10.5, secondaryText, dpi);
        var ftDl = new FormattedText(dlLine, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, 11.5, new SolidColorBrush(DownloadColor), dpi);
        var ftUl = new FormattedText(ulLine, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, 11.5, new SolidColorBrush(UploadColor), dpi);

        double boxW = Math.Max(ftTime.Width, Math.Max(ftDl.Width, ftUl.Width)) + 20;
        double boxH = ftTime.Height + ftDl.Height + ftUl.Height + 18;

        double bx = hx + 12;
        if (bx + boxW > plotRect.Right)
        {
            bx = hx - boxW - 12;
        }
        double by = Math.Clamp(hy - boxH / 2.0, plotRect.Top, plotRect.Bottom - boxH);

        var cardBg = ResolveBrush("SolidBackgroundFillColorSecondaryBrush", new SolidColorBrush(Color.FromArgb(235, 24, 24, 27)));
        var cardBorder = new Pen(new SolidColorBrush(Color.FromArgb(90, 148, 163, 184)), 1);
        cardBorder.Freeze();

        dc.DrawRoundedRectangle(cardBg, cardBorder, new Rect(bx, by, boxW, boxH), 8, 8);
        dc.DrawText(ftTime, new Point(bx + 10, by + 6));
        dc.DrawText(ftDl, new Point(bx + 10, by + 6 + ftTime.Height + 2));
        dc.DrawText(ftUl, new Point(bx + 10, by + 6 + ftTime.Height + ftDl.Height + 4));
    }

    private static void DrawTimeLabel(
        DrawingContext dc,
        string text,
        double x,
        double y,
        Typeface typeface,
        Brush brush,
        double dpi,
        bool alignRight,
        bool center = false)
    {
        var ft = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, 10.5, brush, dpi);
        double tx = alignRight ? x - ft.Width : (center ? x - ft.Width / 2.0 : x);
        dc.DrawText(ft, new Point(tx, y));
    }

    private static double ComputeNiceCeiling(double value)
    {
        if (value <= 1024) return 1024;
        double mag = Math.Pow(2, Math.Floor(Math.Log2(value)));
        double norm = value / mag;
        double niceNorm = norm switch
        {
            <= 1.0 => 1.0,
            <= 1.25 => 1.25,
            <= 1.5 => 1.5,
            <= 2.0 => 2.0,
            _ => 2.0
        };
        return Math.Ceiling(niceNorm * mag * 1.1);
    }

    private static Brush ResolveBrush(string resourceKey, Brush fallback)
    {
        if (Application.Current?.TryFindResource(resourceKey) is Brush b)
        {
            return b;
        }
        return fallback;
    }

    private static Color ResolveColor(string resourceKey, Color fallback)
    {
        if (Application.Current?.TryFindResource(resourceKey) is SolidColorBrush b)
        {
            return b.Color;
        }
        return fallback;
    }
}
