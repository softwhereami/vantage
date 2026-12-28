using System.Globalization;
using System.Windows;
using System.Windows.Media;
using Matrix4x4 = System.Numerics.Matrix4x4;
using Vector3 = System.Numerics.Vector3;

namespace CodexControlCenter.App;

public sealed partial class VaultGraphView
{
    // World coordinates in units of the outer Vault radius. Even at maximum
    // zoom-out the camera is only 23.4 radii away from the sun.
    private static readonly Vector3[] Stars = CreateStars();
    private static readonly Brush Starlight = CreateStarlight();
    private static readonly Brush StarPoint = CreateStarPoint();
    private static Brush CreateStarPoint()
    {
        var point = new SolidColorBrush(Color.FromArgb(148, 188, 213, 226));
        point.Freeze();
        return point;
    }

    private DrawingGroup? sky;
    private (Matrix4x4 View, Vector3 Pivot, double Distance, double Focal, Size Size) skyCamera;

    private static Vector3[] CreateStars()
    {
        var random = new Random(17);
        var stars = new Vector3[2400];
        for (int i = 0; i < stars.Length; i++)
        {
            // Sample uniform solid angles, including at the poles.
            double y = 2 * random.NextDouble() - 1;
            double angle = Math.Tau * random.NextDouble();
            double r = Math.Sqrt(1 - y * y);
            var direction = new Vector3((float)(r * Math.Cos(angle)), (float)y, (float)(r * Math.Sin(angle)));
            stars[i] = direction * (float)(100 + 340 * random.NextDouble());
        }
        return stars;
    }

    private static Brush CreateStarlight()
    {
        var light = new RadialGradientBrush(Color.FromArgb(148, 188, 213, 226), Color.FromArgb(0, 188, 213, 226));
        light.Freeze();
        return light;
    }

    private static Point? ProjectStar(Vector3 star, Matrix4x4 view, Vector3 pivot, double distance, double focal, Size size)
    {
        var local = Vector3.Transform(star - pivot, view);
        double depth = distance - local.Z;
        if (depth <= 0) return null;
        double x = size.Width / 2 + local.X * focal / depth;
        double y = size.Height / 2 + local.Y * focal / depth;
        return x < -2 || y < -2 || x > size.Width + 2 || y > size.Height + 2 ? null : new Point(x, y);
    }

    // Put alpha on the pen. A group opacity around the rulers can require
    // compositing a transparent surface as large as the entire viewport.
    private static Pen FadedPen(Brush brush, double opacity, double width)
    {
        var ink = brush.CloneCurrentValue();
        ink.Opacity *= opacity;
        var pen = new Pen(ink, width);
        pen.Freeze();
        return pen;
    }

    private void DrawBackdrop(DrawingContext dc, Brush rule, Matrix4x4 view, Vector3 pivot, double distance, double focal)
    {
        // Orthographic views keep the sky at a fixed distance as the map scales.
        var camera = (view, pivot, distance, focal, RenderSize);
        if (Navigating)
        {
            // Preserve every star's 3D projection. A single batch of subpixel
            // marks replaces the individual soft gradients during motion.
            var points = new StreamGeometry { FillRule = FillRule.Nonzero };
            using (var path = points.Open())
            {
                for (int i = 0; i < Stars.Length; i++)
                {
                    if (ProjectStar(Stars[i], view, pivot, distance, focal, RenderSize) is not Point p) continue;
                    double r = i % 17 == 0 ? .85 : i % 5 == 0 ? .575 : .425;
                    path.BeginFigure(new(p.X - r, p.Y - r), true, true);
                    path.LineTo(new(p.X + r, p.Y - r), false, false);
                    path.LineTo(new(p.X + r, p.Y + r), false, false);
                    path.LineTo(new(p.X - r, p.Y + r), false, false);
                }
            }
            points.Freeze();
            dc.DrawGeometry(StarPoint, null, points);
        }
        else if (sky is null || skyCamera != camera)
        {
            var field = new DrawingGroup();
            using (var drawing = field.Open())
            {
                for (int i = 0; i < Stars.Length; i++)
                {
                    if (ProjectStar(Stars[i], view, pivot, distance, focal, RenderSize) is not Point p) continue;
                    double radius = i % 17 == 0 ? 1.7 : i % 5 == 0 ? 1.15 : .85;
                    drawing.DrawEllipse(Starlight, null, p, radius, radius);
                }
            }
            field.Freeze();
            sky = field;
            skyCamera = camera;
        }
        if (!Navigating) dc.DrawDrawing(sky);
        var tick = FadedPen(rule, .46, 1);
        for (int i = 0; i < ActualWidth - 20; i += 12)
            dc.DrawLine(tick, new(i + 10, 0), new(i + 10, i % 60 == 0 ? 7 : 3));
        for (int i = 0; i < ActualHeight - 20; i += 12)
            dc.DrawLine(tick, new(0, i + 10), new(i % 60 == 0 ? 7 : 3, i + 10));
    }

    private void DrawNavigator(DrawingContext dc, Matrix4x4 view, Brush accent, Brush rule)
    {
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        void Label(string text, Point p) => dc.DrawText(new FormattedText(text, CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight, LabelTypeface, 10, accent, dpi), p);
        var center = new Point(ActualWidth - 40, 40);
        Point Cube(Vector3 v)
        {
            var q = Vector3.TransformNormal(v, view);
            return center + new Vector(q.X, q.Y) * 12;
        }
        var edge = new Pen(rule, 1);
        var front = new Pen(accent, 1.2);
        for (int i = 0; i < 8; i++)
        {
            var v = new Vector3((i & 1) * 2 - 1, (i & 2) - 1, (i & 4) / 2 - 1);
            foreach (var axis in Axes)
            {
                if (Vector3.Dot(v, axis) > 0) continue;
                var end = v + axis * 2;
                dc.DrawLine(Vector3.TransformNormal(v + axis, view).Z > 0 ? front : edge, Cube(v), Cube(end));
            }
        }
        Label((orthographic ? "ORTHO" : "PERSP") + $"  {zoom:0.0}×", new(12, ActualHeight - 19));

    }

    // Top-down locator. The cross tracks the actual camera pivot in world space.
    private void DrawRadar(DrawingContext dc, Brush accent, Brush rule)
    {
        var edge = new Pen(rule, 1);
        var front = new Pen(accent, 1.2);
        var radar = new Point(ActualWidth - 40, ActualHeight - 40);
        dc.DrawEllipse(null, edge, radar, 25, 25);
        dc.DrawEllipse(null, edge, radar, 13, 13);
        Vector Offset(Vector3 p) => new Vector(p.X, p.Z) * (23 / extent);
        foreach (var orbit in rings)
            if (orbit.Entry.ParentPath.Length == 0)
                dc.DrawEllipse(rule, null, radar + Offset(positions[orbit.Entry.RelativePath]), 1.6, 1.6);
        var delta = Offset(Pivot);
        if (delta.Length > 25) delta *= 25 / delta.Length;
        var target = radar + delta;
        dc.DrawLine(front, target - new Vector(4,0), target + new Vector(4,0));
        dc.DrawLine(front, target - new Vector(0,4), target + new Vector(0,4));
    }

    private static readonly Vector3[] Axes = [Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ];

    private static void DrawTarget(DrawingContext dc, Point center, double radius, Pen pen)
    {
        double r = radius + 6;
        for (int x = -1; x <= 1; x += 2)
            for (int y = -1; y <= 1; y += 2)
            {
                var corner = center + new Vector(x * r, y * r);
                dc.DrawLine(pen, corner, corner - new Vector(4 * x, 0));
                dc.DrawLine(pen, corner, corner - new Vector(0, 4 * y));
            }
    }
}
