/*
 * SpeedChart — минимальный line-chart для скорости up/down.
 * Рисует две полилинии на FrameworkElement.OnRender, без сторонних либ.
 * Перерисовка — только при реплейсе Points (новый массив), никакой подписки
 * на NotifyCollection. ViewModel делает SpeedHistory = newArray раз в секунду.
 */

using System.Windows;
using System.Windows.Media;
using VlessVPN.Services;

namespace VlessVPN.Views;

public class SpeedChart : FrameworkElement
{
    public static readonly DependencyProperty PointsProperty = DependencyProperty.Register(
        nameof(Points), typeof(IEnumerable<NetworkSpeedPoint>), typeof(SpeedChart),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty DownlinkBrushProperty = DependencyProperty.Register(
        nameof(DownlinkBrush), typeof(Brush), typeof(SpeedChart),
        new FrameworkPropertyMetadata(Brushes.DeepSkyBlue, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty UplinkBrushProperty = DependencyProperty.Register(
        nameof(UplinkBrush), typeof(Brush), typeof(SpeedChart),
        new FrameworkPropertyMetadata(Brushes.LimeGreen, FrameworkPropertyMetadataOptions.AffectsRender));

    public IEnumerable<NetworkSpeedPoint>? Points
    {
        get => (IEnumerable<NetworkSpeedPoint>?)GetValue(PointsProperty);
        set => SetValue(PointsProperty, value);
    }

    public Brush DownlinkBrush
    {
        get => (Brush)GetValue(DownlinkBrushProperty);
        set => SetValue(DownlinkBrushProperty, value);
    }

    public Brush UplinkBrush
    {
        get => (Brush)GetValue(UplinkBrushProperty);
        set => SetValue(UplinkBrushProperty, value);
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        var w = ActualWidth;
        var h = ActualHeight;
        if (w <= 0 || h <= 0) return;

        // Фон с небольшой прозрачностью
        dc.DrawRectangle(new SolidColorBrush(Color.FromArgb(10, 255, 255, 255)), null,
            new Rect(0, 0, w, h));

        var list = Points?.ToList();
        if (list == null || list.Count < 2) return;

        var maxBps = 1.0;
        foreach (var p in list)
            if (p.DownlinkBps > maxBps) maxBps = p.DownlinkBps;
        foreach (var p in list)
            if (p.UplinkBps > maxBps) maxBps = p.UplinkBps;

        var n = list.Count;
        var step = w / Math.Max(n - 1, 1);

        double Y(double v) => h - (v / maxBps) * (h - 4) - 2;

        DrawLine(dc, list, step, Y, DownlinkBrush, true);
        DrawLine(dc, list, step, Y, UplinkBrush, false);
    }

    private static void DrawLine(DrawingContext dc, List<NetworkSpeedPoint> pts, double step,
        Func<double, double> yMap, Brush brush, bool downlink)
    {
        var pen = new Pen(brush, 1.5);
        pen.Freeze();

        var fillBrush = brush.Clone();
        if (fillBrush is SolidColorBrush sc)
        {
            sc.Color = Color.FromArgb(40, sc.Color.R, sc.Color.G, sc.Color.B);
            sc.Freeze();
        }

        var geo = new StreamGeometry();
        using (var gc = geo.Open())
        {
            gc.BeginFigure(new Point(0, yMap(downlink ? pts[0].DownlinkBps : pts[0].UplinkBps)), true, true);
            for (int i = 1; i < pts.Count; i++)
            {
                var x = i * step;
                var y = yMap(downlink ? pts[i].DownlinkBps : pts[i].UplinkBps);
                gc.LineTo(new Point(x, y), true, false);
            }
            var baseY = yMap(0);
            gc.LineTo(new Point((pts.Count - 1) * step, baseY), false, false);
            gc.LineTo(new Point(0, baseY), false, false);
        }
        geo.Freeze();
        dc.DrawGeometry(fillBrush, pen, geo);
    }
}
