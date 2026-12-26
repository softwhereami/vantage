using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace CodexControlCenter.App;

/// <summary>Registration marks stay inside the border so hit testing and sizing match a normal panel.</summary>
public sealed class ConsoleFrame : Border
{
    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        if (SystemParameters.HighContrast || ActualWidth < 40 || ActualHeight < 14) return;
        var mark = (Brush)FindResource("Phosphor");
        var rule = (Brush)FindResource("FrameLine");
        var w = ActualWidth;
        var h = ActualHeight;
        foreach (var x in new[] { 0d, w - 1 })
        {
            foreach (var y in new[] { 0d, h - 1 })
            {
                dc.DrawRectangle(mark, null, new Rect(x == 0 ? x : x - 8, y, 9, 1));
                dc.DrawRectangle(mark, null, new Rect(x, y == 0 ? y : y - 4, 1, 5));
            }
        }
        if (h < 44 || w < 140) return;
        dc.DrawRectangle(rule, null, new Rect(16, 2, Math.Min(w * .25, 110), 1));
        for (int i = 0; i < 4; i++)
            dc.DrawRectangle(rule, null, new Rect(w - 19 - i * 5, 2, 3, 1));
    }
}
