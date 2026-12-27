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
    private const double DefaultPitch = -.59;
    private const float FloorHeight = 40;
    private const float MinimumFloorRadius = 105;
    private static readonly Typeface LabelTypeface = new("Consolas");
    private static readonly Brush BranchBrush = FrozenBrush(0x8A, 0x9F, 0xA3);
    private static readonly Brush EdgeBrush = FrozenBrush(0x48, 0x6A, 0x71);
    private static readonly Pen FloorLine = FrozenPen(0x29, 0x3B, 0x41, .8);
    private static readonly Pen FloorAxis = FrozenPen(0x48, 0x6A, 0x71, 1);
    private IReadOnlyList<VaultEntry> entries = [VaultWorkspace.Root];
    private IReadOnlyDictionary<string, VaultEntry> entriesByPath = new Dictionary<string, VaultEntry>(StringComparer.OrdinalIgnoreCase)
        { [""] = VaultWorkspace.Root };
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
    private readonly Dictionary<string, Vector3> displayed = new(StringComparer.OrdinalIgnoreCase) { [""] = Vector3.Zero };
    private readonly Dictionary<string, Vector3> starts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Vector3> targets = new(StringComparer.OrdinalIgnoreCase) { [""] = Vector3.Zero };
    private readonly System.Diagnostics.Stopwatch motionClock = new();
    private double targetYaw = DefaultYaw, targetPitch = DefaultPitch, targetZoom = 1;
    private double startYaw, startPitch, startZoom;
    private bool animating;
    private float floorRadius = MinimumFloorRadius;
    private float startFloorRadius;
    private float targetFloorRadius = MinimumFloorRadius;

    private sealed record ProjectedNode(VaultEntry Entry, Point Center, double Radius, float Depth, double Opacity);

    public event Action<string>? NodeSelected;
    public event Action<string>? NodeOpened;

    public VaultGraphView()
    {
        highlightTimer.Tick += (_, _) => { highlightTimer.Stop(); highlighted = null; InvalidateVisual(); };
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
        Unloaded += (_, _) => { StopMotion(); SnapMotion(); highlightTimer.Stop(); highlighted = null; };
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible && animating) { StopMotion(); SnapMotion(); }
        };
        IsKeyboardFocusedChanged += (_, _) => InvalidateVisual();
    }

    public void SetGraph(IReadOnlyList<VaultEntry> nodes)
    {
        entries = nodes.ToArray();
        nodes = entries;
        var children = nodes.Where(entry => entry.RelativePath.Length != 0)
            .ToLookup(entry => entry.ParentPath, StringComparer.OrdinalIgnoreCase);
        positions.Clear();
        positions.Add("", Vector3.Zero);
        var pending = new Stack<(string Branch, double ArcStart, double Arc, int Level)>();
        pending.Push(("", -Math.PI, Math.PI * 2, 1));
        while (pending.TryPop(out var item)) Place(item.Branch, item.ArcStart, item.Arc, item.Level);
        entries = entries.Where(entry => positions.ContainsKey(entry.RelativePath)).ToArray();
        entriesByPath = entries.ToDictionary(entry => entry.RelativePath, StringComparer.OrdinalIgnoreCase);
        targetFloorRadius = Math.Max(MinimumFloorRadius, positions.Values.Max(position => MathF.Sqrt(position.X * position.X + position.Z * position.Z)) + 38);
        UpdateLayoutTargets();

        void Place(string branch, double arcStart, double arc, int level)
        {
            var siblings = children[branch].OrderByDescending(entry => entry.IsFolder)
                .ThenBy(entry => entry.Label, StringComparer.OrdinalIgnoreCase)
                .ThenBy(entry => entry.RelativePath, StringComparer.OrdinalIgnoreCase).ToArray();
            for (int index = 0; index < siblings.Length; index++)
            {
                var entry = siblings[index];
                double slice = arc / siblings.Length;
                double angle = arcStart + (index + .5) * slice;
                double radius = 95 + (level - 1) * 62;
                // Each level occupies a stable orbit. Folders remain slightly above their notes.
                double y = entry.IsFolder ? -12 : -4;
                if (siblings.Length > 10) radius += index % 3 * 23;
                positions[entry.RelativePath] = new Vector3(
                    (float)(radius * Math.Cos(angle)), (float)y, (float)(radius * Math.Sin(angle)));
                if (entry.IsFolder) pending.Push((entry.RelativePath, angle - slice * .37, slice * .74, level + 1));
            }
        }
    }

    public void SetSelection(string path)
    {
        if (string.Equals(selection, path, StringComparison.OrdinalIgnoreCase)) return;
        selection = path;
        UpdateLayoutTargets();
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

    private void UpdateLayoutTargets()
    {
        targets.Clear();
        foreach (var pair in positions) targets[pair.Key] = pair.Value;
        StartMotion();
    }

    private void StartMotion()
    {
        if (!SystemParameters.ClientAreaAnimation || !IsLoaded || !IsVisible ||
            (yaw == targetYaw && pitch == targetPitch && zoom == targetZoom && floorRadius == targetFloorRadius
            && displayed.Count == targets.Count && targets.All(pair =>
                displayed.TryGetValue(pair.Key, out var current) && current == pair.Value)))
        {
            StopMotion();
            SnapMotion();
            return;
        }
        starts.Clear();
        foreach (var pair in targets)
        {
            starts[pair.Key] = displayed.TryGetValue(pair.Key, out var current) ? current :
                EntryOrigin(pair.Key, pair.Value);
            displayed[pair.Key] = starts[pair.Key];
        }
        startYaw = yaw;
        startPitch = pitch;
        startZoom = zoom;
        startFloorRadius = floorRadius;
        motionClock.Restart();
        if (!animating)
        {
            animating = true;
            CompositionTarget.Rendering += RenderMotion;
        }
        InvalidateVisual();

        Vector3 EntryOrigin(string path, Vector3 fallback)
        {
            return entriesByPath.TryGetValue(path, out var entry) && displayed.TryGetValue(entry.ParentPath, out var parent)
                ? parent : fallback;
        }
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
        foreach (var pair in targets)
            displayed[pair.Key] = Vector3.Lerp(starts[pair.Key], pair.Value, (float)eased);
        yaw = startYaw + (targetYaw - startYaw) * eased;
        pitch = startPitch + (targetPitch - startPitch) * eased;
        zoom = startZoom + (targetZoom - startZoom) * eased;
        floorRadius = startFloorRadius + (targetFloorRadius - startFloorRadius) * (float)eased;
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
        displayed.Clear();
        foreach (var pair in targets) displayed[pair.Key] = pair.Value;
        yaw = targetYaw;
        pitch = targetPitch;
        zoom = targetZoom;
        floorRadius = targetFloorRadius;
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

        if (!SystemParameters.HighContrast)
            dc.DrawRectangle((Brush)FindResource("CoordinateGrid"), null, new Rect(RenderSize));

        double sceneRadius = Math.Sqrt(2 * floorRadius * floorRadius + FloorHeight * FloorHeight);
        double cameraDistance = sceneRadius * 6;
        // The default oblique view projects the floor to a wide rectangle.
        double fit = Math.Min((ActualWidth - 60) / (2.9 * floorRadius), (ActualHeight - 54) / (2.05 * floorRadius));
        double scale = Math.Clamp(fit, .001, 2.5) * zoom;
        var view = Matrix4x4.CreateRotationY((float)yaw) * Matrix4x4.CreateRotationX((float)pitch);
        var origin = new Point(ActualWidth / 2, ActualHeight / 2);

        (Point Center, float Depth, double Scale) Project(Vector3 position)
        {
            var rotated = Vector3.Transform(position, view);
            double depthScale = cameraDistance / (cameraDistance - rotated.Z);
            var center = origin + new Vector(rotated.X, rotated.Y) * (scale * depthScale);
            return (center, rotated.Z, depthScale);
        }

        for (float radius = 95; radius < floorRadius; radius += 62)
        {
            const int segments = 72;
            var previous = Project(new(radius, FloorHeight, 0)).Center;
            for (int index = 1; index <= segments; index++)
            {
                double angle = Math.Tau * index / segments;
                var next = Project(new((float)(radius * Math.Cos(angle)), FloorHeight,
                    (float)(radius * Math.Sin(angle)))).Center;
                dc.DrawLine(FloorLine, previous, next);
                previous = next;
            }
        }
        if (displayed.TryGetValue(selection, out var anchor))
            dc.DrawLine(FloorAxis, Project(new(anchor.X, FloorHeight, anchor.Z)).Center, Project(anchor).Center);

        projection = entries.Select(entry =>
        {
            var (center, depth, depthScale) = Project(displayed[entry.RelativePath]);
            double radius = entry.RelativePath.Length == 0 ? 7.5 : entry.IsFolder ? 5.5 : 4;
            return new ProjectedNode(entry, center, radius * depthScale, depth, Math.Clamp(.77 + depth / cameraDistance, .50, 1));
        }).OrderBy(node => node.Entry.RelativePath.Length == 0).ThenBy(node => node.Depth).ToArray();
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

        var edge = new Pen(EdgeBrush, 1);
        var activeEdge = new Pen(accent, 1.4);
        var folderOutline = new Pen(canvas, 1);
        var nodeOutline = new Pen(canvas, 1.5);
        foreach (var node in projection.Where(node => node.Entry.RelativePath.Length > 0))
        {
            if (!byPath.TryGetValue(node.Entry.ParentPath, out var parent)) continue;
            bool active = IsSelected(node.Entry.RelativePath) || selection.Length != 0 && IsSelected(parent.Entry.RelativePath);
            dc.PushOpacity(active ? 1 : node.Opacity);
            dc.DrawLine(active ? activeEdge : edge, parent.Center, node.Center);
            dc.Pop();
        }

        foreach (var reference in references)
            if (byPath.TryGetValue(reference.From, out var from) && byPath.TryGetValue(reference.To, out var to))
                dc.DrawLine(activeEdge, from.Center, to.Center);

        foreach (var node in projection)
        {
            var entry = node.Entry;
            bool isRoot = entry.RelativePath.Length == 0;
            bool active = IsSelected(entry.RelativePath);
            dc.PushOpacity(isRoot || active ? 1 : node.Opacity);
            var fill = isRoot || active ? accent : entry.IsFolder ? BranchBrush : muted;
            if (entry.IsFolder && !isRoot)
                dc.DrawRectangle(fill, folderOutline, new Rect(node.Center.X - node.Radius, node.Center.Y - node.Radius,
                    node.Radius * 2, node.Radius * 2));
            else
                dc.DrawEllipse(fill, nodeOutline, node.Center, node.Radius, node.Radius);
            if (active)
                dc.DrawEllipse(null, new Pen(accent, 1), node.Center, node.Radius + 3, node.Radius + 3);
            if (string.Equals(highlighted, entry.RelativePath, StringComparison.OrdinalIgnoreCase))
                dc.DrawEllipse(null, new Pen(accent, 2), node.Center, node.Radius + 7, node.Radius + 7);
            dc.Pop();
        }

        var labelBounds = new List<Rect>();
        foreach (var node in projection.Where(n => projection.Length <= 44 || n.Entry.ParentPath.Length == 0 ||
                     IsSelected(n.Entry.RelativePath) || n.Entry.RelativePath == hover).OrderByDescending(node => IsSelected(node.Entry.RelativePath))
                     .ThenByDescending(node => node.Entry.RelativePath.Length == 0)
                     .ThenByDescending(node => node.Depth))
        {
            var entry = node.Entry;
            bool active = IsSelected(entry.RelativePath);
            bool hovered = string.Equals(hover, entry.RelativePath, StringComparison.OrdinalIgnoreCase);
            bool always = active || hovered || entry.RelativePath.Length == 0;
            if (!always && !entry.IsFolder && projection.Length > 14) continue;
            if (!always && entry.IsFolder && projection.Length > 44 && entry.ParentPath.Length != 0) continue;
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
            var labelPosition = new Point(placeRight ? right : left - label.Width, node.Center.Y - label.Height / 2);
            var bounds = new Rect(labelPosition, new Size(label.Width + 4, label.Height));
            if (labelBounds.Any(bounds.IntersectsWith) ||
                (!always && ContainsOther(bounds, node))) continue;
            labelBounds.Add(bounds);
            if (always)
            {
                var backplate = bounds;
                backplate.Inflate(2, 0);
                dc.DrawRectangle(canvas, null, backplate);
            }
            dc.DrawText(label, labelPosition);
        }
    }

    private bool IsSelected(string path) => string.Equals(path, selection, StringComparison.OrdinalIgnoreCase);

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
