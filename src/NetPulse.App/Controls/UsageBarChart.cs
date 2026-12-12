using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using NetPulse.App.Services;
using NetPulse.Core.Models;
using NetPulse.Core.Services;

namespace NetPulse.App.Controls;

public sealed class UsageBarChart : FrameworkElement
{
    public static readonly DependencyProperty BucketsProperty = DependencyProperty.Register(
        nameof(Buckets),
        typeof(IReadOnlyList<UsageBucket>),
        typeof(UsageBarChart),
        new FrameworkPropertyMetadata(null, OnBucketsChanged));

    private static readonly Color DownloadColor = Color.FromRgb(56, 189, 248);  // #38BDF8
    private static readonly Color UploadColor = Color.FromRgb(167, 139, 250);   // #A78BFA

    private const double RevealDurationSeconds = 0.42;
    private const double StaggerShare = 0.285;

    private Point? _mousePos;
    private long _animationStartTicks;
    private double _revealProgress = 1.0;
    private bool _isRenderingHooked;

    public IReadOnlyList<UsageBucket>? Buckets
    {
        get => (IReadOnlyList<UsageBucket>?)GetValue(BucketsProperty);
        set => SetValue(BucketsProperty, value);
    }

    public UsageBarChart()
    {
        ClipToBounds = true;
        SnapsToDevicePixels = true;

        Unloaded += (_, _) =>
        {
            _revealProgress = 1.0;
            DetachRendering();
        };
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible)
            {
                _revealProgress = 1.0;
                DetachRendering();
            }
        };
    }

    private static void OnBucketsChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not UsageBarChart chart)
        {
            return;
        }

        if (FluentMotion.ShouldAnimate &&
            chart.IsVisible &&
            chart.IsLoaded &&
            e.NewValue is IReadOnlyList<UsageBucket> { Count: > 0 })
        {
            chart._revealProgress = 0.0;
            chart._animationStartTicks = Stopwatch.GetTimestamp();
            chart.AttachRendering();
        }
        else
        {
            chart._revealProgress = 1.0;
            chart.DetachRendering();
        }

        chart.InvalidateVisual();
    }

    private void AttachRendering()
    {
        if (_isRenderingHooked)
        {
            return;
        }
        _isRenderingHooked = true;
        CompositionTarget.Rendering += OnCompositionRendering;
    }

    private void DetachRendering()
    {
        if (!_isRenderingHooked)
        {
            return;
        }
        _isRenderingHooked = false;
        CompositionTarget.Rendering -= OnCompositionRendering;
    }

    private void OnCompositionRendering(object? sender, EventArgs e)
    {
        if (!FluentMotion.ShouldAnimate || !IsVisible || !IsLoaded)
        {
            _revealProgress = 1.0;
            DetachRendering();
            InvalidateVisual();
            return;
        }

        double elapsed = Stopwatch.GetElapsedTime(_animationStartTicks).TotalSeconds;
        _revealProgress = Math.Clamp(elapsed / RevealDurationSeconds, 0.0, 1.0);
        if (_revealProgress >= 1.0)
        {
            _revealProgress = 1.0;
            DetachRendering();
        }

        InvalidateVisual();
    }

    private static double EaseOutBack(double t)
    {
        const double c1 = 1.15;
        const double c3 = c1 + 1.0;
        double u = t - 1.0;
        return 1.0 + c3 * u * u * u + c1 * u * u;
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

        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, width, height));

        const double leftMargin = 68;
        const double rightMargin = 16;
        const double topMargin = 14;
        const double bottomMargin = 28;

        var plotRect = new Rect(
            leftMargin,
            topMargin,
            Math.Max(10, width - leftMargin - rightMargin),
            Math.Max(10, height - topMargin - bottomMargin));

        var secondaryText = ResolveBrush("TextFillColorSecondaryBrush", new SolidColorBrush(Color.FromRgb(148, 163, 184)));
        var gridPen = new Pen(new SolidColorBrush(Color.FromArgb(36, 148, 163, 184)), 1);
        gridPen.Freeze();

        var buckets = Buckets ?? Array.Empty<UsageBucket>();
        long rawMax = buckets.Count > 0 ? buckets.Max(b => b.TotalBytes) : 0;
        double maxY = Math.Max(rawMax * 1.12, 1024);

        var typeface = new Typeface("Segoe UI");
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;

        const int gridSteps = 4;
        for (int i = 0; i <= gridSteps; i++)
        {
            double frac = (double)i / gridSteps;
            double y = plotRect.Bottom - frac * plotRect.Height;
            dc.DrawLine(gridPen, new Point(plotRect.Left, y), new Point(plotRect.Right, y));

            var label = ByteFormatter.FormatBytes((long)(maxY * frac));
            var ft = new FormattedText(label, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, 10.5, secondaryText, dpi);
            dc.DrawText(ft, new Point(Math.Max(2, plotRect.Left - ft.Width - 8), y - ft.Height / 2.0));
        }

        if (buckets.Count == 0)
        {
            var emptyText = new FormattedText(
                "No recorded usage data for this period yet.",
                CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                typeface,
                12.5,
                secondaryText,
                dpi);
            dc.DrawText(
                emptyText,
                new Point(plotRect.Left + (plotRect.Width - emptyText.Width) / 2.0,
                          plotRect.Top + (plotRect.Height - emptyText.Height) / 2.0));
            return;
        }

        double slotWidth = plotRect.Width / buckets.Count;
        double barWidth = Math.Clamp(slotWidth * 0.62, 4, 34);
        int labelStep = Math.Max(1, (int)Math.Ceiling(buckets.Count / Math.Max(1.0, plotRect.Width / 64.0)));

        var dlBrush = new SolidColorBrush(DownloadColor);
        var ulBrush = new SolidColorBrush(UploadColor);
        var hoverHighlight = new SolidColorBrush(Color.FromArgb(24, 255, 255, 255));
        dlBrush.Freeze();
        ulBrush.Freeze();
        hoverHighlight.Freeze();

        int? hoveredIndex = null;
        if (_mousePos is { } mp && plotRect.Contains(mp))
        {
            int idx = (int)((mp.X - plotRect.Left) / slotWidth);
            if (idx >= 0 && idx < buckets.Count)
            {
                hoveredIndex = idx;
            }
        }

        for (int i = 0; i < buckets.Count; i++)
        {
            var b = buckets[i];
            double slotX = plotRect.Left + i * slotWidth;
            double barX = slotX + (slotWidth - barWidth) / 2.0;

            if (hoveredIndex == i)
            {
                dc.DrawRoundedRectangle(hoverHighlight, null, new Rect(slotX + 1, plotRect.Top, Math.Max(2, slotWidth - 2), plotRect.Height), 4, 4);
            }

            double barFactor = 1.0;
            if (_revealProgress < 1.0)
            {
                double start = buckets.Count > 1 ? ((double)i / (buckets.Count - 1)) * StaggerShare : 0.0;
                double span = Math.Max(0.2, 1.0 - StaggerShare);
                double localT = Math.Clamp((_revealProgress - start) / span, 0.0, 1.0);
                barFactor = Math.Max(0.0, EaseOutBack(localT));
            }

            double dlH = (b.BytesReceived / maxY) * plotRect.Height * barFactor;
            double ulH = (b.BytesSent / maxY) * plotRect.Height * barFactor;

            dc.PushClip(new RectangleGeometry(plotRect));
            try
            {
                if (dlH > 0.5)
                {
                    double topY = plotRect.Bottom - dlH;
                    dc.DrawRoundedRectangle(
                        dlBrush,
                        null,
                        new Rect(barX, topY, barWidth, dlH),
                        ulH > 0.5 ? 0 : 4,
                        ulH > 0.5 ? 0 : 4);
                }

                if (ulH > 0.5)
                {
                    double topY = plotRect.Bottom - dlH - ulH;
                    dc.DrawRoundedRectangle(ulBrush, null, new Rect(barX, topY, barWidth, ulH), 4, 4);
                }
            }
            finally
            {
                dc.Pop();
            }

            if (i % labelStep == 0 || i == buckets.Count - 1)
            {
                var ft = new FormattedText(b.Label, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, 10, secondaryText, dpi);
                double lx = Math.Clamp(slotX + slotWidth / 2.0 - ft.Width / 2.0, plotRect.Left, plotRect.Right - ft.Width);
                dc.DrawText(ft, new Point(lx, plotRect.Bottom + 6));
            }
        }

        if (hoveredIndex is { } hi && _mousePos is { } pos)
        {
            var hb = buckets[hi];
            var periodFt = new FormattedText(hb.Label, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, 11, ResolveBrush("TextFillColorPrimaryBrush", Brushes.White), dpi);
            var dlFt = new FormattedText($"Down:  {ByteFormatter.FormatBytes(hb.BytesReceived)}", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, 11, dlBrush, dpi);
            var ulFt = new FormattedText($"Up:    {ByteFormatter.FormatBytes(hb.BytesSent)}", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, 11, ulBrush, dpi);
            var totFt = new FormattedText($"Total: {ByteFormatter.FormatBytes(hb.TotalBytes)}", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, 11, secondaryText, dpi);

            double boxW = Math.Max(Math.Max(periodFt.Width, totFt.Width), Math.Max(dlFt.Width, ulFt.Width)) + 22;
            double boxH = periodFt.Height + dlFt.Height + ulFt.Height + totFt.Height + 22;
            double bx = pos.X + 14;
            if (bx + boxW > plotRect.Right)
            {
                bx = pos.X - boxW - 14;
            }
            double by = Math.Clamp(pos.Y - boxH / 2.0, plotRect.Top, plotRect.Bottom - boxH);

            var cardBg = ResolveBrush("SolidBackgroundFillColorSecondaryBrush", new SolidColorBrush(Color.FromArgb(238, 24, 24, 27)));
            var cardBorder = new Pen(new SolidColorBrush(Color.FromArgb(90, 148, 163, 184)), 1);
            cardBorder.Freeze();

            dc.DrawRoundedRectangle(cardBg, cardBorder, new Rect(bx, by, boxW, boxH), 8, 8);
            dc.DrawText(periodFt, new Point(bx + 11, by + 6));
            dc.DrawText(dlFt, new Point(bx + 11, by + 8 + periodFt.Height));
            dc.DrawText(ulFt, new Point(bx + 11, by + 10 + periodFt.Height + dlFt.Height));
            dc.DrawText(totFt, new Point(bx + 11, by + 12 + periodFt.Height + dlFt.Height + ulFt.Height));
        }
    }

    private static Brush ResolveBrush(string resourceKey, Brush fallback)
    {
        if (Application.Current?.TryFindResource(resourceKey) is Brush b)
        {
            return b;
        }
        return fallback;
    }
}
