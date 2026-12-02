using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;

namespace SimpleBurn.Controls;

/// <summary>
/// 进度条：只有「已完成」的那一段填充色，填充段内部叠一道独立滚动的光晕。
/// （需求：灰色轨道不参与流光，流光只在有色部分里向前走。）
/// </summary>
public sealed class GlowProgress : Control
{
    public static readonly StyledProperty<double> ValueProperty =
        AvaloniaProperty.Register<GlowProgress, double>(nameof(Value));

    public static readonly StyledProperty<double> CornerRadiusProperty =
        AvaloniaProperty.Register<GlowProgress, double>(nameof(CornerRadius), 4);

    public static readonly StyledProperty<IBrush?> FillBrushProperty =
        AvaloniaProperty.Register<GlowProgress, IBrush?>(nameof(FillBrush));

    public static readonly StyledProperty<IBrush?> TrackBrushProperty =
        AvaloniaProperty.Register<GlowProgress, IBrush?>(nameof(TrackBrush));

    public static readonly StyledProperty<bool> IsActiveProperty =
        AvaloniaProperty.Register<GlowProgress, bool>(nameof(IsActive));

    static GlowProgress()
    {
        AffectsRender<GlowProgress>(ValueProperty, CornerRadiusProperty, FillBrushProperty, TrackBrushProperty);
    }

    public double Value
    {
        get => GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    public double CornerRadius
    {
        get => GetValue(CornerRadiusProperty);
        set => SetValue(CornerRadiusProperty, value);
    }

    public IBrush? FillBrush
    {
        get => GetValue(FillBrushProperty);
        set => SetValue(FillBrushProperty, value);
    }

    public IBrush? TrackBrush
    {
        get => GetValue(TrackBrushProperty);
        set => SetValue(TrackBrushProperty, value);
    }

    public bool IsActive
    {
        get => GetValue(IsActiveProperty);
        set => SetValue(IsActiveProperty, value);
    }

    private readonly DispatcherTimer _timer;
    private double _phase; // 0..1 循环

    public GlowProgress()
    {
        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(33), DispatcherPriority.Render, (_, _) =>
        {
            _phase += 0.02;
            if (_phase > 1) _phase -= 1;
            InvalidateVisual();
        });
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _timer.Start();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _timer.Stop();
        base.OnDetachedFromVisualTree(e);
    }

    public override void Render(DrawingContext context)
    {
        var rect = new Rect(Bounds.Size);
        if (rect.Width <= 0 || rect.Height <= 0) return;
        double radius = Math.Max(0, CornerRadius);

        if (TrackBrush is { } track)
            context.DrawRectangle(track, null, rect, radius, radius);

        double fraction = Math.Clamp(Value, 0, 100) / 100.0;
        double filled = rect.Width * fraction;
        if (filled <= 0.5 || FillBrush is null) return;

        var fillRect = new Rect(0, 0, filled, rect.Height);
        using (context.PushClip(new RoundedRect(fillRect, radius)))
        {
            context.DrawRectangle(FillBrush, null, fillRect, 0, 0);

            if (!IsActive || filled < 24) return;
            // 光晕只在填充段里走：宽度随填充段自适应，来回一趟约 1.6 秒。
            double band = Math.Min(Math.Max(rect.Height * 9, 48), filled);
            double x = _phase * (filled + band) - band;
            var glow = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative),
                GradientStops =
                {
                    new GradientStop(Color.FromArgb(0, 255, 255, 255), 0),
                    new GradientStop(Color.FromArgb(150, 255, 255, 255), 0.5),
                    new GradientStop(Color.FromArgb(0, 255, 255, 255), 1),
                },
            };
            context.DrawRectangle(glow, null, new Rect(x, 0, band, rect.Height));
        }
    }
}
