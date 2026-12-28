using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace CodexControlCenter.App;

// Keep Border's layout and hit area. Only the painted silhouette changes.
public class InstrumentBorder : Border
{
    public static readonly DependencyProperty MotionProperty = DependencyProperty.Register(
        nameof(Motion), typeof(bool), typeof(InstrumentBorder), new PropertyMetadata(true));
    public bool Motion { get => (bool)GetValue(MotionProperty); set => SetValue(MotionProperty, value); }

    public InstrumentBorder()
    {
        SetResourceReference(MotionProperty, "InstrumentMotion");
    }

    protected override void OnMouseEnter(System.Windows.Input.MouseEventArgs e)
    {
        base.OnMouseEnter(e);
        if (Motion && SystemParameters.ClientAreaAnimation && !SystemParameters.HighContrast && this is not ConsoleFrame)
            BeginAnimation(OpacityProperty, new DoubleAnimation(.75, 1, TimeSpan.FromMilliseconds(120))
                { FillBehavior = FillBehavior.Stop });
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        var t = BorderThickness;
        if (SystemParameters.HighContrast || w < 38 || h < 19 || t.Left == 0 || t.Top == 0 || t.Right == 0 || t.Bottom == 0)
        {
            base.OnRender(dc);
            return;
        }

        double cut = this is ConsoleFrame && w > 160 ? 10 : h < 26 ? 4 : 6;
        // Clip the rim out of the centre so transparent tabs stay transparent.
        StreamGeometry Silhouette(bool rim)
        {
            var geometry = new StreamGeometry { FillRule = FillRule.EvenOdd };
            using var path = geometry.Open();
            void Trace(double l, double y, double r, double b, double c)
            {
                path.BeginFigure(new(l, y), true, true);
                path.LineTo(new(r - c, y), true, false);
                path.LineTo(new(r, y + c), true, false);
                path.LineTo(new(r, b), true, false);
                path.LineTo(new(l, b), true, false);
            }
            if (rim) Trace(0, 0, w, h, cut);
            Trace(t.Left, t.Top, w - t.Right, h - t.Bottom, cut - .5);
            return geometry;
        }
        dc.DrawGeometry(Background, null, Silhouette(false));
        dc.DrawGeometry(BorderBrush, null, Silhouette(true));
    }
}

public sealed class ConsoleFrame : InstrumentBorder
{
    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        double w = ActualWidth, h = ActualHeight;
        if (SystemParameters.HighContrast || w < 40 || h < 14) return;
        var mark = (Brush)FindResource("Phosphor");
        var rule = (Brush)FindResource("FrameLine");
        dc.DrawRectangle(mark, null, new Rect(0, 0, 12, 2));
        dc.DrawRectangle(mark, null, new Rect(0, 0, 2, 7));
        dc.DrawRectangle(mark, null, new Rect(w - 12, h - 2, 12, 2));
        dc.DrawRectangle(mark, null, new Rect(w - 2, h - 7, 2, 7));
        if (h < 44 || w < 140) return;
        dc.DrawRectangle(rule, null, new Rect(18, 3, Math.Min(w * .24, 96), 1));
        for (int i = 0; i < 4; i++)
            dc.DrawLine(new Pen(rule, 1.4), new(w - 24 - i * 5, 2), new(w - 27 - i * 5, 5));
    }
}
