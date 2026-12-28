using System.Globalization;
using Matrix4x4 = System.Numerics.Matrix4x4;
using Vector3 = System.Numerics.Vector3;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using CodexControlCenter.Core;

namespace CodexControlCenter.App;

public sealed partial class VaultGraphView : FrameworkElement
{
    private const double DefaultYaw = .37;
    private const double DefaultPitch = -.72;
    private static readonly Typeface LabelTypeface = new("Consolas");
    private static readonly Pen SolarRing = FrozenPen(0x45, 0x68, 0x73, 1);
    private static readonly Pen MoonRing = FrozenPen(0x28, 0x40, 0x48, .85);
    private static readonly Brush Sun = Sphere("#FFF8DC", "#FFB555", "#DE7734");
    private static readonly Brush BranchBrush = FrozenBrush(0x8A, 0x9F, 0xA3);
    private static readonly Brush Sunlight = Glow();
    private readonly record struct Orbit(VaultEntry Entry, float Radius, double Phase, double Speed, Vector3 Axis)
    {
        public Vector3 Offset(double angle) => Radius * ((float)Math.Cos(angle) * Vector3.UnitX + (float)Math.Sin(angle) * Axis);
    }
    private readonly List<Orbit> orbits = [];
    private readonly List<Orbit> rings = [];
    private readonly Dictionary<string, (float Inner, float Outer)> sizes = new(StringComparer.OrdinalIgnoreCase);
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
    private Brush? trailInk;
    private Pen[] trailPens = [];
    private double orbitSeconds;
    private double yaw = DefaultYaw;
    private double pitch = DefaultPitch;
    private double zoom = 1;
    private Point? rotationAnchor;
    private MouseButton dragButton;
    private ModifierKeys dragModifiers;
    private Vector3 pan;
    private string pivotPath = "";
    private bool orthographic;
    private Matrix4x4 View => Matrix4x4.CreateRotationY((float)yaw) * Matrix4x4.CreateRotationX((float)pitch);
    private double Fit => Math.Max(.00001, (Math.Min(ActualWidth, ActualHeight) - 54) / (2.16 * extent));
    private Vector3 Pivot => positions.GetValueOrDefault(pivotPath) + pan;
    private bool orbiting;
    private readonly System.Diagnostics.Stopwatch motionClock = new();
    private double targetYaw = DefaultYaw, targetPitch = DefaultPitch, targetZoom = 1;
    private double startYaw, startPitch, startZoom;
    private bool animating;
    private sealed record ProjectedNode(VaultEntry Entry, Point Center, double Radius, float Depth, double Opacity, double Scale);

    public event Action<string>? NodeSelected;
    public event Action<string>? NodeOpened;

    private static readonly DependencyProperty AllowMotionProperty = DependencyProperty.Register(
        "AllowMotion", typeof(bool), typeof(VaultGraphView), new PropertyMetadata(true, (target, _) =>
        {
            var graph = (VaultGraphView)target;
            graph.UpdateMotion();
            if (!graph.CanAnimate && graph.animating) { graph.StopMotion(); graph.SnapMotion(); }
            graph.InvalidateVisual();
        }));
    private bool CanAnimate => (bool)GetValue(AllowMotionProperty) && SystemParameters.ClientAreaAnimation && !SystemParameters.HighContrast;

    public VaultGraphView()
    {
        SetResourceReference(AllowMotionProperty, "AllowMotion");
        highlightTimer.Tick += (_, _) => { highlightTimer.Stop(); highlighted = null; InvalidateVisual(); };
        InitializeLayers();
        dragTimer.Tick += (_, _) =>
        {
            dragTimer.Stop();
            if (orbiting && IsVisible && IsLoaded) DrawDragFrame();
        };
        SetResourceReference(CameraRateProperty, "VaultCameraFps");
        orbitTimer.Tick += (_, _) => AnimateOrbits();
        IsEnabledChanged += (_, _) => UpdateMotion();
        MouseEnter += (_, _) => UpdateMotion();
        Focusable = true;
        ClipToBounds = true;
        MouseDown += (_, e) =>
        {
            if (e.ChangedButton is not (MouseButton.Middle or MouseButton.Right) || IsMouseCaptured) return;
            dragButton = e.ChangedButton;
            dragModifiers = Keyboard.Modifiers;
            StopMotion();
            targetZoom = zoom;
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
        MouseUp += (_, e) =>
        {
            if (e.ChangedButton != dragButton || !IsMouseCaptured) return;
            if (IsMouseCaptured) ReleaseMouseCapture();
            e.Handled = true;
        };
        LostMouseCapture += (_, _) =>
        {
            rotationAnchor = null;
            orbiting = false;
            if (!animating) CancelCameraFrame();
            InvalidateVisual();
            Wake();
            Cursor = null;
        };
        MouseMove += (_, e) =>
        {
            var position = e.GetPosition(this);
            if (rotationAnchor is Point previous)
            {
                if ((dragButton == MouseButton.Middle ? e.MiddleButton : e.RightButton) != MouseButtonState.Pressed)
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
                if (dragModifiers.HasFlag(ModifierKeys.Shift)) Pan(movement);
                else if (dragModifiers.HasFlag(ModifierKeys.Control))
                {
                    zoom = targetZoom = Math.Clamp(zoom * Math.Exp(-movement.Y * .01), .15, 256);
                    RequestCameraFrame();
                }
                else Rotate(movement.X * .009, -movement.Y * .009);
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
            Wake();
            hover = null;
            ToolTip = null;
            InvalidateVisual();
        };
        MouseLeftButtonDown += (_, e) =>
        {
            Focus();
            if (IsMouseCaptured || Hit(e.GetPosition(this)) is not { } entry) return;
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
            Wake();
            switch (e.Key)
            {
                case Key.Left: Rotate(-.15, 0); break;
                case Key.Right: Rotate(.15, 0); break;
                case Key.Up: Rotate(0, -.15); break;
                case Key.Down: Rotate(0, .15); break;
                case Key.Add or Key.OemPlus: SetZoom(targetZoom * 1.14); break;
                case Key.Subtract or Key.OemMinus: SetZoom(targetZoom / 1.14); break;
                case Key.NumPad1: SetView(0, 0); break;
                case Key.NumPad3: SetView(-Math.PI / 2, 0); break;
                case Key.NumPad7: SetView(0, -Math.PI / 2); break;
                case Key.NumPad5: orthographic = !orthographic; InvalidateVisual(); break;
                case Key.Decimal or Key.OemPeriod: FrameSelection(); break;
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
            CheckVisibility();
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
        // Measure from the leaves up. A branch reserves the entire sweep of its
        // descendants, even when two neighboring systems line up with the sun.
        var parents = new List<string> { "" };
        for (int i = 0; i < parents.Count; i++)
            foreach (var child in children[parents[i]])
                if (child.IsFolder) parents.Add(child.RelativePath);

        sizes.Clear();
        var tracks = new Dictionary<string, (float Radius, int Ring, int Slot, int Count)>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in parents.AsEnumerable().Reverse())
        {
            var folders = children[path].Where(e => e.IsFolder).ToArray();
            var files = children[path].Where(e => !e.IsFolder).ToArray();
            float edge = path.Length == 0 ? 58 : 16;
            int ring = 0;
            // File rings sit inside the folder ring. More distant rings can
            // carry more points at the same minimum chord spacing.
            for (int start = 0; start < files.Length; ring++)
            {
                float radius = edge + 10;
                int count = Math.Min(files.Length - start, (int)(Math.PI / Math.Asin(9 / radius)));
                for (int slot = 0; slot < count; slot++)
                    tracks[files[start++].RelativePath] = (radius, ring, slot, count);
                edge = radius + 10;
            }

            float inner = edge;
            if (path.Length == 0)
            {
                foreach (var folder in folders)
                {
                    float sweep = sizes[folder.RelativePath].Outer;
                    float radius = edge + sweep + 18;
                    tracks[folder.RelativePath] = (radius, ring++, 0, 1);
                    edge = radius + sweep;
                }
            }
            else if (folders.Length > 0)
            {
                // Only-child chains point outward together, so their length
                // grows linearly even in a deeply nested hierarchy.
                float sweep = folders.Max(f => sizes[f.RelativePath].Outer);
                float radius = folders.Length == 1
                    ? edge + sizes[folders[0].RelativePath].Inner + 10
                    : Math.Max(edge + sweep + 10, (sweep + 6) / MathF.Sin(MathF.PI / folders.Length));
                for (int slot = 0; slot < folders.Length; slot++)
                    tracks[folders[slot].RelativePath] = (radius, ring, slot, folders.Length);
                edge = radius + sweep;
                if (folders.Length > 1) inner = edge;
            }
            sizes[path] = (inner, edge);
        }

        extent = Math.Max(100, sizes[""].Outer);
        var directions = new Dictionary<string, (double Phase, double Speed)>(StringComparer.OrdinalIgnoreCase);
        foreach (var parent in parents)
        {
            foreach (var entry in children[parent])
            {
                var (radius, ring, slot, count) = tracks[entry.RelativePath];

                double phase = .12 + ring * 2.4 + Math.Tau * slot / count;
                double speed = parent.Length == 0 ? .047 / (1 + ring * .32) : .15 / (1 + ring * .2);
                if (entry.IsFolder)
                {
                    if (parent.Length > 0 && count == 1 && directions.TryGetValue(parent, out var direction))
                        (phase, speed) = direction;
                    else if (parent.Length > 0)
                        speed = .085;
                    // Start a fresh outward chain under each branching point.
                    if (parent.Length > 0 && count == 1) directions[entry.RelativePath] = (phase, speed);
                }
                // Siblings share a plane. Keep single-folder chains aligned
                // so the swept space measured above stays valid in 3D.
                double inclination = parent.Length == 0 ? .11 * Math.Sin(2.4 * ring) :
                    entry.IsFolder ? .22 : -.16;
                var axis = new Vector3(0, (float)Math.Sin(inclination), (float)Math.Cos(inclination));
                var orbit = new Orbit(entry, radius, phase, speed, axis);
                if (slot == 0) rings.Add(orbit);
                orbits.Add(orbit);
            }
        }
        PositionAt(orbitClock.Elapsed.TotalSeconds);
        if (!positions.ContainsKey(pivotPath)) ResetView();
        projection = [];
        cachedScene = null;
        UpdateMotion();
        InvalidateVisual();
    }

    private void PositionAt(double seconds)
    {
        orbitSeconds = seconds;
        foreach (var orbit in orbits)
        {
            double angle = orbit.Phase + orbit.Speed * seconds;
            positions[orbit.Entry.RelativePath] = positions[orbit.Entry.ParentPath] +
                orbit.Offset(angle);
        }
    }

    public void PauseOrbits(bool pause)
    {
        paused = pause;
        Wake();
    }

    public void SetSelection(string path)
    {
        if (string.Equals(selection, path, StringComparison.OrdinalIgnoreCase)) return;
        selection = path;
        Wake();
        InvalidateVisual();
    }

    public void SetReferences(IReadOnlyList<VaultEdge> edges)
    {
        references = edges;
        InvalidateVisual();
    }

    public void Highlight(string path)
    {
        if (!IsVisible || !CanAnimate || !positions.ContainsKey(path)) return;
        highlighted = path;
        highlightTimer.Stop();
        highlightTimer.Start();
        InvalidateVisual();
    }

    private void Pan(Vector delta)
    {
        // Move the orbit pivot in the camera's right/up plane at the current depth.
        var local = new Vector3((float)delta.X, (float)delta.Y, 0) / (float)(Fit * zoom);
        pan -= Vector3.TransformNormal(local, Matrix4x4.Transpose(View));
        RequestCameraFrame();
    }

    private void SetView(double heading, double elevation)
    {
        targetYaw = yaw + Math.IEEERemainder(heading - yaw, Math.Tau);
        targetPitch = elevation;
        orthographic = true;
        StartMotion();
    }

    public void FrameSelection()
    {
        if (!positions.ContainsKey(selection)) return;
        pivotPath = selection;
        pan = Vector3.Zero;
        double radius = sizes.TryGetValue(selection, out var bounds) ? bounds.Outer : 25;
        SetZoom(extent / Math.Max(25, radius));
    }

    public void ResetView()
    {
        pivotPath = "";
        pan = Vector3.Zero;
        orthographic = false;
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
            pitch = startPitch = targetPitch = Math.Clamp(pitch + y, -Math.PI / 2, Math.PI / 2);
            RequestCameraFrame();
            return;
        }
        targetYaw += x;
        targetPitch = Math.Clamp(targetPitch + y, -Math.PI / 2, Math.PI / 2);
        StartMotion();
    }

    private void SetZoom(double value)
    {
        targetZoom = Math.Clamp(value, .15, 256);
        StartMotion();
    }

    private void StartMotion()
    {
        Wake();
        if (!CanAnimate || !IsLoaded || !IsVisible || covered)
        {
            StopMotion();
            SnapMotion();
            return;
        }
        startYaw = yaw;
        startPitch = pitch;
        startZoom = zoom;
        motionClock.Restart();
        dragTimer.Stop();
        animating = true;
        RequestCameraFrame();
    }

    // Input updates the camera immediately. Only the latest state needs to be
    // submitted to WPF at the next frame deadline, even for high-polling mice.
    private static readonly DependencyProperty CameraRateProperty = DependencyProperty.Register(
        "CameraRate", typeof(int), typeof(VaultGraphView), new PropertyMetadata(90));
    private bool cameraPending;
    private readonly System.Windows.Threading.DispatcherTimer dragTimer = new(System.Windows.Threading.DispatcherPriority.Render);
    private readonly System.Diagnostics.Stopwatch frameTime = System.Diagnostics.Stopwatch.StartNew();
    private TimeSpan nextFrame;
    private bool Navigating => orbiting || animating;

    private void RequestCameraFrame()
    {
        if (!Navigating || !IsLoaded)
        {
            InvalidateVisual();
            return;
        }
        // Direct manipulation should never have to wait for the WPF layout
        // pass. A one-shot timer flushes the final input between deadlines.
        if (!animating) { DrawDragFrame(); return; }
        if (cameraPending) return;
        cameraPending = true;
        CompositionTarget.Rendering += RenderMotion;
    }

    private void CancelCameraFrame()
    {
        if (cameraPending) CompositionTarget.Rendering -= RenderMotion;
        cameraPending = false;
        dragTimer.Stop();
    }

    private void DrawDragFrame()
    {
        var now = frameTime.Elapsed;
        if (TakeCameraFrame(now))
        {
            dragTimer.Stop();
            DrawCamera();
        }
        else if (!dragTimer.IsEnabled)
        {
            dragTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(1, Math.Ceiling((nextFrame - now).TotalMilliseconds)));
            dragTimer.Start();
        }
    }

    private void RenderMotion(object? sender, EventArgs e)
    {
        if (!IsVisible || !IsLoaded)
        {
            StopMotion();
            return;
        }
        if (!TakeCameraFrame(frameTime.Elapsed)) return;
        double t = Math.Clamp(motionClock.Elapsed.TotalMilliseconds / 240, 0, 1);
        if (!CanAnimate || t >= 1)
        {
            StopMotion();
            SnapMotion();
            return;
        }
        double eased = 1 - Math.Pow(1 - t, 3);
        yaw = startYaw + (targetYaw - startYaw) * eased;
        pitch = startPitch + (targetPitch - startPitch) * eased;
        zoom = startZoom + (targetZoom - startZoom) * eased;
        DrawCamera();
    }

    private bool TakeCameraFrame(TimeSpan now)
    {
        if (now < nextFrame) return false;

        // Keep the deadline anchored to the previous frame so small timing
        // errors don't accumulate. Drop missed frames after a stall.
        int rate = Saver ? 30 : Math.Clamp((int)GetValue(CameraRateProperty), 30, 144);
        if (orbits.Count > 1000) rate = Math.Min(rate, 60);
        var interval = TimeSpan.FromSeconds(1d / rate);
        nextFrame = (now - nextFrame >= interval ? now : nextFrame) + interval;
        return true;
    }

    private void StopMotion()
    {
        CancelCameraFrame();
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

    private VaultEntry? Hit(Point position)
    {
        // Frontmost visible marker wins over a hidden marker at the same pixel.
        for (int i = projection.Length - 1; i >= 0; i--)
            if ((projection[i].Center - position).Length <= projection[i].Radius) return projection[i].Entry;
        var nearest = projection.MinBy(node => (node.Center - position).LengthSquared);
        return nearest != null && (nearest.Center - position).Length <= Math.Max(9, nearest.Radius + 3)
            ? nearest.Entry : null;
    }

    protected override void OnRender(DrawingContext dc)
    {
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));
        DrawCamera();
    }

    private void DrawCamera()
    {
        DrawScene();
        using var overlay = instruments.RenderOpen();
        var accent = (Brush)FindResource("Accent");
        if (IsKeyboardFocused) overlay.DrawRectangle(null, new Pen(accent, 1), new Rect(RenderSize));
        if (!SystemParameters.HighContrast && ActualWidth >= 320 && ActualHeight >= 155)
            DrawNavigator(overlay, View, accent, (Brush)FindResource("Muted"));
    }

    private void DrawScene()
    {
        if (ActualWidth <= 0 || ActualHeight <= 0) return;
        var canvas = (Brush)FindResource("Canvas");
        var ink = (Brush)FindResource("Ink");
        var muted = (Brush)FindResource("Muted");
        var accent = (Brush)FindResource("Accent");

        bool contrast = SystemParameters.HighContrast;
        bool single = TryFindResource("SingleAccent") is true;
        double scale = Fit * zoom;
        var view = View;
        var pivot = Pivot;
        var origin = new Point(ActualWidth / 2, ActualHeight / 2);
        double distance = extent * 3.5 / zoom;
        bool showGrid = !contrast && TryFindResource("CoordinateGrid") is Brush grid && grid != Brushes.Transparent;
        double nearZ = distance * .965;
        Vector3 Camera(Vector3 point) => Vector3.Transform(point - pivot, view);
        double ScaleAt(float z) => orthographic ? scale : scale * distance / (distance - z);
        Point Screen(Vector3 point) => origin + new Vector(point.X, point.Y) * ScaleAt(point.Z);

        bool preview = Navigating;
        var contrastRing = new Pen(muted, 1);
        void DrawRing(DrawingContext dc, Orbit ring, Vector3 center, double size, Pen stroke)
        {
            int segments = preview ? (int)Math.Clamp(5 * Math.Sqrt(size), 12, 128)
                                   : (int)Math.Clamp(8 * Math.Sqrt(size), 20, 256);
            var circle = UnitCircle(segments);
            var right = Vector3.TransformNormal(Vector3.UnitX, view) * ring.Radius;
            var forward = Vector3.TransformNormal(ring.Axis, view) * ring.Radius;
            Vector3 Vertex(int i) => center + circle[i].X * right + circle[i].Y * forward;
            var geometry = new StreamGeometry();
            using (var path = geometry.Open())
            {
                var previous = Vertex(0);
                bool connected = false;
                for (int i = 1; i <= segments; i++)
                {
                    var next = Vertex(i);
                    var a = previous;
                    var b = next;
                    previous = next;
                    if (!orthographic)
                    {
                        if (a.Z >= nearZ && b.Z >= nearZ) { connected = false; continue; }
                        if (a.Z >= nearZ || b.Z >= nearZ)
                        {
                            var clipped = Vector3.Lerp(a, b, (float)((nearZ - a.Z) / (b.Z - a.Z)));
                            if (a.Z >= nearZ) a = clipped;
                            else b = clipped;
                        }
                    }
                    if (!connected) path.BeginFigure(Screen(a), false, false);
                    path.LineTo(Screen(b), true, true);
                    connected = orthographic || next.Z < nearZ;
                }
            }
            geometry.Freeze();
            dc.DrawGeometry(null, contrast || single ? contrastRing : stroke, geometry);
        }

        bool navigation = !contrast && ActualWidth >= 320 && ActualHeight >= 155;
        var scene = new SceneKey(RenderSize, view, pivot, zoom, orthographic, showGrid, single, contrast,
            canvas, muted, accent, VisualTreeHelper.GetDpi(this).DpiScaleX, preview);
        if (cachedScene != scene)
        {
            using var background = backdrop.RenderOpen();
            background.PushClip(new RectangleGeometry(new Rect(RenderSize)));
            background.DrawRectangle(canvas, null, new Rect(RenderSize));
            if (showGrid)
                DrawBackdrop(background, muted, view, pivot / extent, orthographic ? 3.5 : distance / extent, scale * distance);

            // Draw the orbital plane in world coordinates, fading it out at close range.
            if (showGrid && zoom < 3)
            {
                var line = FadedPen(muted, Math.Clamp((3 - zoom) * .07, 0, .14), .75);
                for (int i = -6; i <= 6; i++)
                {
                    float a = extent * i / 6;
                    float b = MathF.Sqrt(Math.Max(0, extent * extent - a * a));
                    void Draw(Vector3 start, Vector3 end)
                    {
                        var p = Camera(start);
                        var q = Camera(end);
                        if (orthographic || (p.Z < nearZ && q.Z < nearZ)) background.DrawLine(line, Screen(p), Screen(q));
                    }
                    Draw(new(a, 0, -b), new(a, 0, b));
                    Draw(new(-b, 0, a), new(b, 0, a));
                }
            }

            foreach (var ring in rings)
            {
                if (ring.Entry.ParentPath.Length != 0) continue;
                var center = Camera(Vector3.Zero);
                if (!orthographic && center.Z - ring.Radius >= nearZ) continue;
                double size = ring.Radius * ScaleAt((float)Math.Min(center.Z, nearZ));
                if (size >= 2) DrawRing(background, ring, center, size, SolarRing);
            }
            background.Pop();
            cachedScene = scene;
        }

        // Rasterize only a stationary backdrop. Camera movement and following
        // a moving branch would otherwise upload a fresh surface every frame.
        if (pivotPath.Length == 0 && !animating && !orbiting && orbitClock.IsRunning &&
            ActualWidth * ActualHeight * scene.Dpi * scene.Dpi <= 8_000_000)
        {
            if (backdrop.CacheMode is not BitmapCache cache || cache.RenderAtScale != scene.Dpi)
                backdrop.CacheMode = new BitmapCache(scene.Dpi);
        }
        else if (backdrop.CacheMode != null) backdrop.CacheMode = null;

        using var dc = moving.RenderOpen();

        ProjectedNode? Project(VaultEntry entry)
        {
            var rotated = Camera(positions[entry.RelativePath]);
            if (!orthographic && rotated.Z >= nearZ) return null;
            var center = Screen(rotated);
            double localScale = ScaleAt(rotated.Z);
            double radius = entry.RelativePath.Length == 0 ? Math.Clamp(42 * localScale, 5, 14) :
                entry.IsFolder && entry.ParentPath.Length == 0 ? Math.Clamp(14 * localScale, 3, 11) :
                (entry.IsFolder ? 5 : 3) * Math.Min(localScale * 1.45, 1.2);
            double opacity = Math.Clamp(.83 + .55 * rotated.Z / distance, .38, 1);
            return new(entry, center, Math.Max(.65, radius), rotated.Z, opacity, localScale);
        }

        projection = orbits.Select(o => Project(o.Entry)).Append(Project(VaultWorkspace.Root))
            .OfType<ProjectedNode>().OrderBy(n => n.Depth).ToArray();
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
        var nodeOutline = new Pen(canvas, Math.Min(1, scale));
        if (!ReferenceEquals(trailInk, accent))
        {
            trailInk = accent;
            trailPens = Enumerable.Range(0, 11).Select(k => FadedPen(accent, (11 - k) * .07, 1.6)).ToArray();
        }
        foreach (var ring in rings)
        {
            string parent = ring.Entry.ParentPath;
            var center = Camera(positions[parent]);
            if (!orthographic && center.Z - ring.Radius >= nearZ) continue;
            double size = ring.Radius * ScaleAt((float)Math.Min(center.Z, nearZ));
            if (size < 2) continue;
            if (parent.Length != 0 && (!preview || size >= 5)) DrawRing(dc, ring, center, size, MoonRing);
            if (contrast || parent.Length != 0 || !ring.Entry.IsFolder || size < 20) continue;
            double phase = ring.Phase + ring.Speed * orbitSeconds;
            var tail = center + Vector3.TransformNormal(ring.Offset(phase), view);
            for (int k = 1; k <= 10; k += preview ? 3 : 1)
            {
                var next = center + Vector3.TransformNormal(ring.Offset(phase - k * .034), view);
                if (orthographic || (next.Z < nearZ && tail.Z < nearZ))
                {
                    dc.DrawLine(trailPens[k], Screen(tail), Screen(next));
                }
                tail = next;
            }
        }
        if (selection.Length > 0 && byPath.TryGetValue(selection, out var selected) &&
            byPath.TryGetValue(selected.Entry.ParentPath, out var owner))
            dc.DrawLine(activeEdge, owner.Center, selected.Center);

        var link = new Pen(accent, 1.3) { DashStyle = new DashStyle([4, 4], -orbitSeconds * 6) };
        foreach (var reference in references)
            if (byPath.TryGetValue(reference.From, out var from) && byPath.TryGetValue(reference.To, out var to))
                dc.DrawLine(link, from.Center, to.Center);

        foreach (var node in projection)
        {
            var entry = node.Entry;
            if (node.Center.X < -48 || node.Center.X > ActualWidth + 48 || node.Center.Y < -48 || node.Center.Y > ActualHeight + 48) continue;
            bool isRoot = entry.RelativePath.Length == 0;
            bool active = IsSelected(entry.RelativePath);
            bool fade = !preview && !isRoot && !active && entry.IsFolder;
            if (fade) dc.PushOpacity(node.Opacity);
            var fill = contrast || single ? (active || isRoot ? accent : ink) :
                isRoot ? Sun : active ? accent : entry.IsFolder ? BranchBrush : ink;
            if (isRoot && !contrast && !single) dc.DrawEllipse(Sunlight, null, node.Center, node.Radius * 3.3, node.Radius * 3.3);
            if (entry.IsFolder && !isRoot)
                dc.DrawRectangle(fill, nodeOutline, new Rect(node.Center.X - node.Radius, node.Center.Y - node.Radius,
                    2 * node.Radius, 2 * node.Radius));
            else
                dc.DrawEllipse(fill, preview && !isRoot && node.Radius < 2 ? null : nodeOutline, node.Center, node.Radius, node.Radius);
            if (active) DrawTarget(dc, node.Center, node.Radius, activeEdge);
            else if (hover == entry.RelativePath)
                dc.DrawEllipse(null, new Pen(accent, 1), node.Center, node.Radius + 3, node.Radius + 3);
            if (string.Equals(highlighted, entry.RelativePath, StringComparison.OrdinalIgnoreCase))
                dc.DrawEllipse(null, new Pen(accent, 2), node.Center, node.Radius + 7, node.Radius + 7);
            if (fade) dc.Pop();
        }

        var labelBounds = new List<Rect>();
        if (navigation)
        {
            labelBounds.Add(new Rect(ActualWidth - 72, 0, 72, 72));
            labelBounds.Add(new Rect(0, ActualHeight - 24, 108, 24));
            if (ActualHeight >= 245) labelBounds.Add(new Rect(ActualWidth - 72, ActualHeight - 72, 72, 72));
        }
        bool InFocus(VaultEntry entry) => pivotPath.Length > 0 && entry.IsFolder &&
            string.Equals(entry.ParentPath, pivotPath, StringComparison.OrdinalIgnoreCase);
        foreach (var node in projection.Where(n => projection.Length <= 12 || n.Entry.ParentPath.Length == 0 || InFocus(n.Entry) ||
                     IsSelected(n.Entry.RelativePath) || n.Entry.RelativePath == hover).OrderByDescending(node => IsSelected(node.Entry.RelativePath))
                     .ThenByDescending(node => node.Entry.RelativePath.Length == 0)
                     .ThenByDescending(node => node.Depth))
        {
            var entry = node.Entry;
            bool active = IsSelected(entry.RelativePath);
            bool hovered = string.Equals(hover, entry.RelativePath, StringComparison.OrdinalIgnoreCase);
            bool always = active || hovered || entry.RelativePath.Length == 0;
            if (!always && !entry.IsFolder && projection.Length > 8) continue;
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
            if (available < 20 || !new Rect(RenderSize).Contains(node.Center)) continue;
            label.MaxTextWidth = Math.Min(label.MaxTextWidth, available);
            double gap = node.Radius + (active ? 10 : 6);
            if (!active && !hovered && (entry.ParentPath.Length == 0 || InFocus(entry)) && entry.RelativePath.Length > 0 &&
                sizes.TryGetValue(entry.RelativePath, out var boundsOfBranch))
                gap = Math.Max(gap, boundsOfBranch.Outer * node.Scale + 4);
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
        using var radar = locator.RenderOpen();
        if (navigation && ActualHeight >= 245) DrawRadar(radar, accent, muted);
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
