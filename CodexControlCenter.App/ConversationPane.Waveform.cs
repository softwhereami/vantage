using System.Windows;
using System.Windows.Media;

namespace CodexControlCenter.App;

public sealed class ConversationPaneWaveform : FrameworkElement
{
    private readonly double[] _levels = new double[15];
    private int _next;

    public void PushLevel(int percent)
    {
        _levels[_next] = Math.Pow(Math.Clamp(percent, 0, 100) / 100d, .62);
        _next = (_next + 1) % _levels.Length;
        InvalidateVisual();
    }

    public void Clear()
    {
        Array.Clear(_levels);
        _next = 0;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        var ink = TryFindResource("Accent") as Brush ?? Brushes.White;
        var step = ActualWidth / _levels.Length;
        for (var column = 0; column < _levels.Length; column++)
        {
            var level = _levels[(_next + column) % _levels.Length];
            var height = Math.Max(2, ActualHeight * level);
            drawingContext.DrawRoundedRectangle(ink, null,
                new Rect(column * step, (ActualHeight - height) / 2, step * .53, height), 1, 1);
        }
    }
}
