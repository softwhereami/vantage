using System.Windows;
using System.Windows.Media;

namespace CodexControlCenter.App;

public sealed class AgentBadge : FrameworkElement
{
    static AgentBadge() => TagProperty.OverrideMetadata(typeof(AgentBadge),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    protected override void OnRender(DrawingContext dc)
    {
        if (Tag is not string id) return;
        // A mirrored 5x5 identity mark stays stable when the agent is renamed.
        uint bits = 17;
        foreach (char c in id) bits = unchecked(bits * 31 + c);
        var ink = TryFindResource("AgentInk") as Brush ?? Brushes.White;
        for (int y = 0; y < 5; y++)
            for (int x = 0; x < 5; x++)
                if ((bits & (1 << (3 * y + Math.Min(x, 4 - x)))) != 0 || (x == 2 && y == 2))
                    dc.DrawRectangle(ink, null, new Rect(1 + x * 4, 1 + y * 4, 3, 3));
    }
}

public sealed class ActivityTrace : FrameworkElement
{
    static ActivityTrace() => TagProperty.OverrideMetadata(typeof(ActivityTrace),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    protected override void OnRender(DrawingContext dc)
    {
        int[] bins = new int[30];
        var now = DateTimeOffset.Now;
        if (Tag is IEnumerable<DateTimeOffset> times)
            foreach (var at in times)
            {
                double age = (now - at).TotalSeconds;
                if (age is >= 0 and < 300) bins[29 - (int)(age / 10)]++;
            }
        double step = ActualWidth / bins.Length;
        double scale = ActualHeight / Math.Max(1, bins.Max());
        var ink = TryFindResource("AgentInk") as Brush ?? Brushes.White;
        var rule = TryFindResource("FrameLine") as Brush ?? Brushes.Gray;
        for (int i = 0; i < bins.Length; i++)
        {
            double height = Math.Max(2, bins[i] * scale);
            dc.DrawRectangle(bins[i] == 0 ? rule : ink, null, new Rect(i * step, ActualHeight - height, step * .68, height));
        }
    }
}
