#nullable enable
using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;

namespace PkgMergeGui.LightGui;

/// <summary>
/// Progress bar with diagonal "candy-cane" stripes that slide forward while work is running.
/// The constant motion makes waiting feel shorter even when the percentage moves slowly.
/// </summary>
public sealed class CandyBar : Control
{
    public static readonly StyledProperty<double> ValueProperty = AvaloniaProperty.Register<CandyBar, double>(nameof(Value));
    public static readonly StyledProperty<bool> IsActiveProperty = AvaloniaProperty.Register<CandyBar, bool>(nameof(IsActive));
    public static readonly StyledProperty<IBrush?> FillAProperty = AvaloniaProperty.Register<CandyBar, IBrush?>(nameof(FillA));
    public static readonly StyledProperty<IBrush?> FillBProperty = AvaloniaProperty.Register<CandyBar, IBrush?>(nameof(FillB));

    public double Value { get => GetValue(ValueProperty); set => SetValue(ValueProperty, value); }
    public bool IsActive { get => GetValue(IsActiveProperty); set => SetValue(IsActiveProperty, value); }
    public IBrush? FillA { get => GetValue(FillAProperty); set => SetValue(FillAProperty, value); }
    public IBrush? FillB { get => GetValue(FillBProperty); set => SetValue(FillBProperty, value); }

    const double StripeWidth = 14;      // width of one coloured stripe
    const double PixelsPerSecond = 110; // slide speed: deliberately brisk

    DispatcherTimer? _timer;
    double _phase;
    DateTime _last;

    static CandyBar()
    {
        AffectsRender<CandyBar>(ValueProperty, IsActiveProperty, FillAProperty, FillBProperty);
        IsActiveProperty.Changed.AddClassHandler<CandyBar>((bar, _) => bar.UpdateTimer());
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        UpdateTimer();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _timer?.Stop();
    }

    void UpdateTimer()
    {
        if (IsActive && VisualRoot != null)
        {
            _last = DateTime.UtcNow;
            _timer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
            _timer.Tick -= OnTick;
            _timer.Tick += OnTick;
            _timer.Start();
        }
        else _timer?.Stop();
        InvalidateVisual();
    }

    void OnTick(object? sender, EventArgs e)
    {
        var now = DateTime.UtcNow;
        double dt = (now - _last).TotalSeconds;
        _last = now;
        _phase = (_phase + dt * PixelsPerSecond) % (StripeWidth * 2);
        InvalidateVisual();
    }

    public override void Render(DrawingContext ctx)
    {
        double w = Bounds.Width, h = Bounds.Height;
        double fillW = w * Math.Clamp(Value, 0, 100) / 100.0;
        if (IsActive && fillW < 8) fillW = Math.Min(w, 8);   // always show a little life once work has started
        if (fillW <= 0 || FillA == null) return;

        ctx.FillRectangle(FillA, new Rect(0, 0, fillW, h));
        if (FillB == null) return;

        using (ctx.PushClip(new Rect(0, 0, fillW, h)))
        {
            double period = StripeWidth * 2;
            for (double x = -h - period + _phase; x < fillW + h; x += period)
            {
                var g = new StreamGeometry();
                using (var c = g.Open())
                {
                    c.BeginFigure(new Point(x, h), true);
                    c.LineTo(new Point(x + StripeWidth, h));
                    c.LineTo(new Point(x + StripeWidth + h, 0));
                    c.LineTo(new Point(x + h, 0));
                    c.EndFigure(true);
                }
                ctx.DrawGeometry(FillB, null, g);
            }
        }
    }
}
