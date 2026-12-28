using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Matrix4x4 = System.Numerics.Matrix4x4;
using Vector3 = System.Numerics.Vector3;

namespace CodexControlCenter.App;

public sealed partial class VaultGraphView
{
    private readonly DrawingVisual backdrop = new();
    private readonly DrawingVisual moving = new();
    private readonly DrawingVisual instruments = new();
    private readonly DrawingVisual locator = new();
    private readonly DispatcherTimer visibilityTimer = new(DispatcherPriority.Background)
        { Interval = TimeSpan.FromMilliseconds(500) };
    private Window? hostWindow;
    private long lastInput;
    private bool covered;
    internal bool Sleeping { get; private set; }
    internal event Action<bool>? SleepChanged;

    private readonly record struct SceneKey(Size Size, Matrix4x4 View, Vector3 Pivot, double Zoom, bool Ortho,
        bool Grid, bool Single, bool Contrast, Brush Canvas, Brush Muted, Brush Accent, double Dpi, bool Preview);
    private SceneKey? cachedScene;

    // Bounded table shared by all rings of the same resolution. Rotation only
    // changes the projected basis vectors, not the samples around a unit circle.
    private static readonly System.Numerics.Vector2[]?[] circles = new System.Numerics.Vector2[257][];
    private static System.Numerics.Vector2[] UnitCircle(int segments)
    {
        if (circles[segments] is { } cached) return cached;
        var points = new System.Numerics.Vector2[segments + 1];
        for (int i = 0; i < segments; i++)
        {
            double angle = Math.Tau * i / segments;
            points[i] = new((float)Math.Cos(angle), (float)Math.Sin(angle));
        }
        points[segments] = points[0];
        return circles[segments] = points;
    }
    private static readonly DependencyProperty SaverProperty = DependencyProperty.Register(
        "Saver", typeof(bool), typeof(VaultGraphView), new PropertyMetadata(false, (target, _) =>
            ((VaultGraphView)target).UpdateMotion()));
    private bool Saver => (bool)GetValue(SaverProperty);
    private bool Idle => Environment.TickCount64 - lastInput >= 4000;

    protected override int VisualChildrenCount => 4;
    protected override Visual GetVisualChild(int index) => index switch
    {
        0 => backdrop, 1 => moving, 2 => instruments, 3 => locator,
        _ => throw new ArgumentOutOfRangeException(nameof(index))
    };

    private void InitializeLayers()
    {
        AddVisualChild(backdrop);
        AddVisualChild(moving);
        AddVisualChild(instruments);
        AddVisualChild(locator);
        SetResourceReference(SaverProperty, "GpuSaver");
        visibilityTimer.Tick += (_, _) => CheckVisibility();
        Loaded += (_, _) =>
        {
            hostWindow = Window.GetWindow(this);
            if (hostWindow != null) hostWindow.StateChanged += WindowStateChanged;
            CheckVisibility();
            Wake();
        };
        Unloaded += (_, _) =>
        {
            if (hostWindow != null) hostWindow.StateChanged -= WindowStateChanged;
            hostWindow = null;
            visibilityTimer.Stop();
            orbitTimer.Stop();
            orbitClock.Stop();
            backdrop.CacheMode = null;
        };
    }

    private void WindowStateChanged(object? sender, EventArgs e) => CheckVisibility();

    private void Wake()
    {
        lastInput = Environment.TickCount64;
        UpdateMotion();
    }

    private void CheckVisibility()
    {
        bool hidden = !IsVisible || hostWindow?.WindowState == WindowState.Minimized;
        bool wasCovered = covered;
        covered = hidden || FullyCovered();
        if (covered && animating) { StopMotion(); SnapMotion(); }
        if (wasCovered && !covered) Wake();
        else UpdateMotion();
    }

    // Probe the map, not just the foreground window. A visible side-by-side Vault
    // should keep moving. No window titles or other processes' contents are read.
    private bool FullyCovered()
    {
        if (PresentationSource.FromVisual(this) is not HwndSource source || ActualWidth < 2 || ActualHeight < 2)
            return false;
        var start = PointToScreen(new Point(1, 1));
        var end = PointToScreen(new Point(ActualWidth - 1, ActualHeight - 1));
        for (int y = 0; y <= 4; y++)
            for (int x = 0; x <= 4; x++)
            {
                var p = new System.Drawing.Point((int)(start.X + (end.X - start.X) * x / 4),
                    (int)(start.Y + (end.Y - start.Y) * y / 4));
                var hit = WindowFromPoint(p);
                if (hit == source.Handle || IsChild(source.Handle, hit)) return false;
            }
        return true;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(System.Drawing.Point point);
    [DllImport("user32.dll", EntryPoint = "IsChild")]
    private static extern bool IsChild(IntPtr parent, IntPtr child);

    private void UpdateMotion()
    {
        bool eligible = IsLoaded && IsVisible && IsEnabled && !paused && CanAnimate &&
            orbits.Count > 0 && hostWindow?.WindowState != WindowState.Minimized;
        bool sleep = eligible && Saver && Idle;
        if (sleep != Sleeping)
        {
            Sleeping = sleep;
            SleepChanged?.Invoke(sleep);
        }
        visibilityTimer.IsEnabled = eligible && !sleep;
        if (!eligible || covered || IsMouseOver || IsMouseCaptured || sleep)
        {
            orbitTimer.Stop();
            orbitClock.Stop();
            return;
        }

        // Positions use elapsed time. Throttling changes sampling, not orbital speeds.
        int ms = Saver ? 250 : Idle ? 200 : 80;
        if (orbits.Count > 1000) ms = Math.Max(ms, 250);
        if (orbitTimer.Interval.TotalMilliseconds != ms)
            orbitTimer.Interval = TimeSpan.FromMilliseconds(ms);
        orbitClock.Start();
        orbitTimer.Start();
    }

    private void AnimateOrbits()
    {
        orbitTimer.Stop();
        if (!Navigating && orbitClock.IsRunning && CanAnimate && !covered && !(Saver && Idle))
        {
            PositionAt(orbitClock.Elapsed.TotalSeconds);
            DrawScene();
        }
        UpdateMotion();
    }
}
