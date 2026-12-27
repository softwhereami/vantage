using System.Globalization;
using Matrix4x4 = System.Numerics.Matrix4x4;
using Vector3 = System.Numerics.Vector3;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using CodexControlCenter.Core;

namespace CodexControlCenter.App;

public sealed class VaultGraphView : FrameworkElement
{
    private const double DefaultYaw = .37;
    private const double DefaultPitch = -1.04;
    private static readonly Typeface LabelTypeface = new("Consolas");
    private static readonly Pen SolarRing = FrozenPen(0x39, 0x58, 0x62, 1);
    private static readonly Pen MoonRing = FrozenPen(0x28, 0x40, 0x48, .85);
    private static readonly Brush Sun = Sphere("#FFF8DC", "#FFB555", "#DE7734");
    private static readonly Brush[] Planets =
    [
        Sphere("#E4FFFF", "#5AC6CE", "#21637D"),
        Sphere("#E3ECFF", "#82A9EF", "#404F97"),
        Sphere("#E9FFED", "#74D6AF", "#2F756C"),
        Sphere("#F4E8FF", "#B09EE3", "#675391")
    ];
    private static readonly Brush Sunlight = Glow();
    private readonly record struct Orbit(VaultEntry Entry, float Radius, double Phase, double Speed, int Family);
    private readonly List<Orbit> orbits = [];
    private readonly List<(string Parent, float Radius)> rings = [];
    private readonly System.Diagnostics.Stopwatch orbitClock = new();
    private readonly System.Windows.Threading.DispatcherTimer orbitTimer =
        new(System.Windows.Threading.DispatcherPriority.ApplicationIdle);
    private bool paused;
    private float extent = 100;
    private IReadOnlyList<VaultEdge> references = [];
    private readonly Dictionary<string, Vector3> positions = new(StringComparer.OrdinalIgnoreCase) { [""] = Vector3.Zero };
    private ProjectedNode[] projection = [];
    private string selection = "";
    private string? hover;
    private string? highlighted;
    private readonly System.Windows.Threading.DispatcherTimer highlightTimer = new() { Interval = TimeSpan.FromSeconds(1.4) };
    private double yaw = DefaultYaw;
    private double pitch = DefaultPitch;
    private double zoom = 1;
    private Point? rotationAnchor;
    private bool orbiting;
    private readonly System.Diagnostics.Stopwatch motionClock = new();
    private double targetYaw = DefaultYaw, targetPitch = DefaultPitch, targetZoom = 1;
    private double startYaw, startPitch, startZoom;
    private bool animating;
    private sealed record ProjectedNode(VaultEntry Entry, Point Center, double Radius, float Depth, double Opacity, int Family);

    public event Action<string>? NodeSelected;
    public event Action<string>? NodeOpened;

    public VaultGraphView()
    {
        highlightTimer.Tick += (_, _) => { highlightTimer.Stop(); highlighted = null; InvalidateVisual(); };
        orbitTimer.Tick += (_, _) =>
        {
            orbitTimer.Stop();
            if (!SystemParameters.ClientAreaAnimation) { UpdateMotion(); return; }
            PositionAt(orbitClock.Elapsed.TotalSeconds);
            InvalidateVisual();
        };
        Loaded += (_, _) => UpdateMotion();
        IsEnabledChanged += (_, _) => UpdateMotion();
        MouseEnter += (_, _) => UpdateMotion();
        Focusable = true;
        ClipToBounds = true;
        MouseRightButtonDown += (_, e) =>
        {
            Focus();
            if (CaptureMouse())
            {
                startYaw = targetYaw = yaw;
                startPitch = targetPitch = pitch;
                rotationAnchor = e.GetPosition(this);
                orbiting = false;
                hover = null;
                ToolTip = null;
                InvalidateVisual();
            }
            e.Handled = true;
        };
        MouseRightButtonUp += (_, e) =>
        {
            if (IsMouseCaptured) ReleaseMouseCapture();
            e.Handled = true;
        };
        LostMouseCapture += (_, _) =>
        {
            rotationAnchor = null;
            orbiting = false;
            Cursor = null;
        };
        MouseMove += (_, e) =>
        {
            var position = e.GetPosition(this);
            if (rotationAnchor is Point previous)
            {
                if (e.RightButton != MouseButtonState.Pressed)
                {
                    ReleaseMouseCapture();
                    return;
                }
                var movement = position - previous;
                if (!orbiting)
                {
                    if (Math.Abs(movement.X) < SystemParameters.MinimumHorizontalDragDistance &&
                        Math.Abs(movement.Y) < SystemParameters.MinimumVerticalDragDistance) return;
                    orbiting = true;
                    Cursor = Cursors.SizeAll;
                }
                rotationAnchor = position;
                Rotate(movement.X * .009, -movement.Y * .009);
                e.Handled = true;
            }
            else
            {
                var found = Hit(position);
                if (hover == found?.RelativePath) return;
                hover = found?.RelativePath;
                ToolTip = found?.Label;
                InvalidateVisual();
            }
        };
        MouseLeave += (_, _) =>
        {
            UpdateMotion();
            hover = null;
            ToolTip = null;
            InvalidateVisual();
        };
        MouseLeftButtonDown += (_, e) =>
        {
            Focus();
            if (Hit(e.GetPosition(this)) is not { } entry) return;
            if (e.ClickCount > 1) NodeOpened?.Invoke(entry.RelativePath);
            else NodeSelected?.Invoke(entry.RelativePath);
            e.Handled = true;
        };
        MouseWheel += (_, e) =>
        {
            SetZoom(targetZoom * Math.Pow(1.14, e.Delta / 120.0));
            e.Handled = true;
        };
        KeyDown += (_, e) =>
        {
            switch (e.Key)
            {
                case Key.Left: Rotate(-.15, 0); break;
                case Key.Right: Rotate(.15, 0); break;
                case Key.Up: Rotate(0, -.15); break;
                case Key.Down: Rotate(0, .15); break;
                case Key.Add or Key.OemPlus: SetZoom(targetZoom * 1.14); break;
                case Key.Subtract or Key.OemMinus: SetZoom(targetZoom / 1.14); break;
                case Key.Home: ResetView(); break;
                case Key.Escape when IsMouseCaptured: ReleaseMouseCapture(); break;
                case Key.Enter: NodeOpened?.Invoke(selection); break;
                default: return;
            }
            e.Handled = true;
        };
        Unloaded += (_, _) => { orbitTimer.Stop(); orbitClock.Stop(); StopMotion(); SnapMotion(); highlightTimer.Stop(); highlighted = null; };
        IsVisibleChanged += (_, _) =>
        {
            UpdateMotion();
            if (!IsVisible && animating) { StopMotion(); SnapMotion(); }
        };
        IsKeyboardFocusedChanged += (_, _) => InvalidateVisual();
    }

    public void SetGraph(IReadOnlyList<VaultEntry> nodes)
    {
        var children = nodes.Where(entry => entry.RelativePath.Length != 0)
            .OrderByDescending(entry => entry.IsFolder)
            .ThenBy(entry => entry.Label, StringComparer.OrdinalIgnoreCase)
            .ThenBy(entry => entry.RelativePath, StringComparer.OrdinalIgnoreCase)
            .ToLookup(entry => entry.ParentPath, StringComparer.OrdinalIgnoreCase);
        orbits.Clear();
        rings.Clear();
        positions.Clear();
        positions[""] = Vector3.Zero;
        extent = 100;
        // Visit parents first so a single forward pass moves each entire subsystem.
        var pending = new Queue<(string Path, int Level, int Family, float Reach)>();
        pending.Enqueue(("", 0, 0, 0));
        while (pending.TryDequeue(out var parent))
        {
            var siblings = children[parent.Path].ToArray();
            bool solar = parent.Level == 0;
            int capacity = solar ? Math.Max(1, (siblings.Length + 3) / 4) : 10;
            for (int i = 0; i < siblings.Length; i++)
            {
                int ring = i / capacity;
                int count = Math.Min(capacity, siblings.Length - ring * capacity);
                float radius = solar ? 100 + ring * 100 :
                    Math.Max(10, 38f / parent.Level) + ring * 14;
                if (i % capacity == 0) rings.Add((parent.Path, radius));
                double phase = .12 + ring * 2.4 + parent.Family * .83 + parent.Level * 1.7 + Math.Tau * (i % capacity) / count;
                double speed = solar ? .047 / (1 + ring * .32) : (.13 + .02 * (parent.Level % 3)) / (1 + ring * .2);
                var entry = siblings[i];
                int family = solar ? i : parent.Family;
                orbits.Add(new(entry, radius, phase, speed, family));
                float reach = parent.Reach + radius;
                extent = Math.Max(extent, reach);
                if (entry.IsFolder) pending.Enqueue((entry.RelativePath, parent.Level + 1, family, reach));
            }
        }
        PositionAt(orbitClock.Elapsed.TotalSeconds);
        projection = [];
        orbitTimer.Interval = TimeSpan.FromMilliseconds(orbits.Count > 1000 ? 200 : 40);
        UpdateMotion();
        InvalidateVisual();
    }

    private void PositionAt(double seconds)
    {
        foreach (var orbit in orbits)
        {
            double angle = orbit.Phase + orbit.Speed * seconds;
            positions[orbit.Entry.RelativePath] = positions[orbit.Entry.ParentPath] +
                new Vector3((float)Math.Cos(angle), 0, (float)Math.Sin(angle)) * orbit.Radius;
        }
    }

    public void PauseOrbits(bool pause)
    {
        paused = pause;
        UpdateMotion();
    }

    private void UpdateMotion()
    {
        if (IsLoaded && IsVisible && IsEnabled && !paused && !IsMouseOver &&
            SystemParameters.ClientAreaAnimation && orbits.Count > 0)
        {
            orbitClock.Start();
            orbitTimer.Start();
        }
        else
        {
            orbitClock.Stop();
            orbitTimer.Stop();
        }
    }

    public void SetSelection(string path)
    {
        if (string.Equals(selection, path, StringComparison.OrdinalIgnoreCase)) return;
        selection = path;
        InvalidateVisual();
    }

    public void SetReferences(IReadOnlyList<VaultEdge> edges)
    {
        references = edges;
        InvalidateVisual();
    }

    public void Highlight(string path)
    {
        if (!IsVisible || !SystemParameters.ClientAreaAnimation || !positions.ContainsKey(path)) return;
        highlighted = path;
        highlightTimer.Stop();
        highlightTimer.Start();
        InvalidateVisual();
    }

    public void ResetView()
    {
        targetYaw = yaw + Math.IEEERemainder(DefaultYaw - yaw, Math.Tau);
        targetPitch = DefaultPitch;
        targetZoom = 1;
        StartMotion();
    }

    private void Rotate(double x, double y)
    {
        if (orbiting)
        {
            yaw = startYaw = targetYaw = Math.IEEERemainder(yaw + x, Math.Tau);
            pitch = startPitch = targetPitch = Math.Clamp(pitch + y, -1.45, 1.10);
            InvalidateVisual();
            return;
        }
        targetYaw += x;
        targetPitch = Math.Clamp(targetPitch + y, -1.45, 1.10);
        StartMotion();
    }

    private void SetZoom(double value)
    {
        targetZoom = Math.Clamp(value, .45, 4);
        StartMotion();
    }

    private void StartMotion()
    {
        if (!SystemParameters.ClientAreaAnimation || !IsLoaded || !IsVisible)
        {
            StopMotion();
            SnapMotion();
            return;
        }
        startYaw = yaw;
        startPitch = pitch;
        startZoom = zoom;
        motionClock.Restart();
        if (!animating)
        {
            animating = true;
            CompositionTarget.Rendering += RenderMotion;
        }
        InvalidateVisual();
    }

    private void RenderMotion(object? sender, EventArgs e)
    {
        double t = Math.Clamp(motionClock.Elapsed.TotalMilliseconds / 240, 0, 1);
        if (!SystemParameters.ClientAreaAnimation || t >= 1)
        {
            StopMotion();
            SnapMotion();
            return;
        }
        double eased = 1 - Math.Pow(1 - t, 3);
        yaw = startYaw + (targetYaw - startYaw) * eased;
        pitch = startPitch + (targetPitch - startPitch) * eased;
        zoom = startZoom + (targetZoom - startZoom) * eased;
        InvalidateVisual();
    }

    private void StopMotion()
    {
        if (animating) CompositionTarget.Rendering -= RenderMotion;
        animating = false;
        motionClock.Stop();
    }

    private void SnapMotion()
    {
        yaw = targetYaw;
        pitch = targetPitch;
        zoom = targetZoom;
        InvalidateVisual();
    }

    private VaultEntry? Hit(Point position) => projection.Reverse().FirstOrDefault(node =>
        (node.Center - position).Length <= Math.Max(9, node.Radius + 3))?.Entry;

    protected override void OnRender(DrawingContext dc)
    {
        var canvas = (Brush)FindResource("Canvas");
        var ink = (Brush)FindResource("Ink");
        var muted = (Brush)FindResource("Muted");
        var accent = (Brush)FindResource("Accent");
        dc.DrawRectangle(canvas, IsKeyboardFocused ? new Pen(accent, 1) : null, new Rect(RenderSize));

        bool contrast = SystemParameters.HighContrast;
        double scale = Math.Max(.001, Math.Min(ActualWidth - 54, (ActualHeight - 54) / .87) / (2 * extent)) * zoom;
        var view = Matrix4x4.CreateRotationY((float)yaw) * Matrix4x4.CreateRotationX((float)pitch);
        var origin = new Point(ActualWidth / 2, ActualHeight / 2);
        ProjectedNode Project(VaultEntry entry, int family)
        {
            var rotated = Vector3.Transform(positions[entry.RelativePath], view);
            var center = origin + new Vector(rotated.X, rotated.Y) * scale;
            double radius = entry.RelativePath.Length == 0 ? 14 :
                entry.IsFolder ? entry.ParentPath.Length == 0 ? 9 : 5 : 3;
            if (entry.RelativePath.Length != 0)
                radius *= Math.Clamp(Math.Sqrt(scale * 1.6), .38, 1.3);
            return new(entry, center, radius, rotated.Z, .84 + .16 * rotated.Z / extent, family);
        }

        projection = orbits.Select(o => Project(o.Entry, o.Family)).OrderBy(n => n.Depth)
            .Append(Project(VaultWorkspace.Root, 0)).ToArray();
        var byPath = projection.ToDictionary(node => node.Entry.RelativePath, StringComparer.OrdinalIgnoreCase);
        // Label placement needs to avoid nearby nodes. Bucket them once per frame
        // so a wide Vault does not scan every node for every branch label.
        const double cellSize = 32;
        var cells = new Dictionary<(int X, int Y), List<ProjectedNode>>();
        foreach (var node in projection)
        {
            var key = ((int)Math.Floor(node.Center.X / cellSize), (int)Math.Floor(node.Center.Y / cellSize));
            if (!cells.TryGetValue(key, out var cell)) cells[key] = cell = [];
            cell.Add(node);
        }
        bool ContainsOther(Rect bounds, ProjectedNode node)
        {
            int left = (int)Math.Floor(bounds.Left / cellSize), right = (int)Math.Floor(bounds.Right / cellSize);
            int top = (int)Math.Floor(bounds.Top / cellSize), bottom = (int)Math.Floor(bounds.Bottom / cellSize);
            for (int x = left; x <= right; x++)
                for (int y = top; y <= bottom; y++)
                    if (cells.TryGetValue((x,y), out var cell) && cell.Any(other => other != node && bounds.Contains(other.Center)))
                        return true;
            return false;
        }

        var activeEdge = new Pen(accent, 1.4);
        var nodeOutline = new Pen(canvas, 1);
        var contrastRing = new Pen(muted, 1);
        foreach (var (parent, radius) in rings)
        {
            double size = radius * scale;
            if (size < 5) continue;
            var pen = contrast ? contrastRing : parent.Length == 0 ? SolarRing : MoonRing;
            dc.DrawEllipse(null, pen, byPath[parent].Center, size, size * Math.Abs(Math.Sin(pitch)));
        }
        if (selection.Length > 0 && byPath.TryGetValue(selection, out var selected))
            dc.DrawLine(activeEdge, byPath[selected.Entry.ParentPath].Center, selected.Center);

        foreach (var reference in references)
            if (byPath.TryGetValue(reference.From, out var from) && byPath.TryGetValue(reference.To, out var to))
                dc.DrawLine(activeEdge, from.Center, to.Center);

        foreach (var node in projection)
        {
            var entry = node.Entry;
            bool isRoot = entry.RelativePath.Length == 0;
            bool active = IsSelected(entry.RelativePath);
            bool fade = !isRoot && !active && entry.IsFolder;
            if (fade) dc.PushOpacity(node.Opacity);
            var fill = contrast ? (active || isRoot ? accent : ink) :
                isRoot ? Sun : active ? accent : entry.IsFolder ? Planets[node.Family % Planets.Length] : ink;
            if (isRoot && !contrast) dc.DrawEllipse(Sunlight, null, node.Center, 46, 46);
            dc.DrawEllipse(fill, nodeOutline, node.Center, node.Radius, node.Radius);
            if (active || hover == entry.RelativePath)
                dc.DrawEllipse(null, new Pen(accent, 1), node.Center, node.Radius + 3, node.Radius + 3);
            if (string.Equals(highlighted, entry.RelativePath, StringComparison.OrdinalIgnoreCase))
                dc.DrawEllipse(null, new Pen(accent, 2), node.Center, node.Radius + 7, node.Radius + 7);
            if (fade) dc.Pop();
        }

        var labelBounds = new List<Rect>();
        foreach (var node in projection.Where(n => projection.Length <= 12 || n.Entry.ParentPath.Length == 0 ||
                     IsSelected(n.Entry.RelativePath) || n.Entry.RelativePath == hover).OrderByDescending(node => IsSelected(node.Entry.RelativePath))
                     .ThenByDescending(node => node.Entry.RelativePath.Length == 0)
                     .ThenByDescending(node => node.Depth))
        {
            var entry = node.Entry;
            bool active = IsSelected(entry.RelativePath);
            bool hovered = string.Equals(hover, entry.RelativePath, StringComparison.OrdinalIgnoreCase);
            bool always = active || hovered || entry.RelativePath.Length == 0;
            if (!always && !entry.IsFolder && projection.Length > 8) continue;
            if (!always && entry.IsFolder && projection.Length > 12 && entry.ParentPath.Length != 0) continue;
            var label = new FormattedText(entry.Label, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                LabelTypeface, 13, always || entry.IsFolder ? ink : muted, VisualTreeHelper.GetDpi(this).PixelsPerDip)
            {
                MaxTextWidth = 160,
                MaxLineCount = 1,
                Trimming = TextTrimming.CharacterEllipsis
            };
            double left = node.Center.X - node.Radius - 6;
            double right = node.Center.X + node.Radius + 6;
            bool placeRight = ActualWidth - right - 8 >= label.Width || ActualWidth - right > left;
            double available = placeRight ? ActualWidth - right - 8 : left - 8;
            if (available < 20) continue;
            label.MaxTextWidth = Math.Min(label.MaxTextWidth, available);
            double gap = entry.ParentPath.Length == 0 && entry.RelativePath.Length > 0
                ? Math.Max(node.Radius + 5, 38 * scale * Math.Abs(Math.Sin(pitch)) + 6) : node.Radius + 6;
            double x = node.Center.X - label.Width / 2;
            Point[] candidates =
            [
                new(x, node.Center.Y + gap),
                new(x, node.Center.Y - gap - label.Height),
                new(placeRight ? right : left - label.Width, node.Center.Y - label.Height / 2),
                new(placeRight ? left - label.Width : right, node.Center.Y - label.Height / 2)
            ];
            foreach (var point in candidates)
            {
                var bounds = new Rect(point, new Size(label.Width, label.Height));
                bounds.Inflate(3, 1);
                if (!new Rect(RenderSize).Contains(bounds) || labelBounds.Any(bounds.IntersectsWith) ||
                    (!always && ContainsOther(bounds, node))) continue;
                labelBounds.Add(bounds);
                dc.DrawRoundedRectangle(canvas, null, bounds, 3, 3);
                dc.DrawText(label, point);
                break;
            }
        }
        // Let expensive frames finish before scheduling another update.
        if (orbitClock.IsRunning && !orbitTimer.IsEnabled) orbitTimer.Start();
    }

    private bool IsSelected(string path) => string.Equals(path, selection, StringComparison.OrdinalIgnoreCase);

    private static Brush Sphere(string light, string mid, string dark)
    {
        var brush = new RadialGradientBrush { Center = new(.3, .25), GradientOrigin = new(.3, .25), RadiusX = .78, RadiusY = .78 };
        brush.GradientStops.Add(new((Color)ColorConverter.ConvertFromString(light), 0));
        brush.GradientStops.Add(new((Color)ColorConverter.ConvertFromString(mid), .58));
        brush.GradientStops.Add(new((Color)ColorConverter.ConvertFromString(dark), 1));
        brush.Freeze();
        return brush;
    }

    private static Brush Glow()
    {
        var brush = new RadialGradientBrush(Color.FromArgb(145, 255, 168, 53), Color.FromArgb(0, 255, 168, 53));
        brush.Freeze();
        return brush;
    }

    private static Pen FrozenPen(byte red, byte green, byte blue, double thickness)
    {
        var pen = new Pen(FrozenBrush(red, green, blue), thickness);
        pen.Freeze();
        return pen;
    }

    private static Brush FrozenBrush(byte red, byte green, byte blue)
    {
        var brush = new SolidColorBrush(Color.FromRgb(red, green, blue));
        brush.Freeze();
        return brush;
    }
}
