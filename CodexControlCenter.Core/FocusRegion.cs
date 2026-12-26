using System.Text.Json;

namespace CodexControlCenter.Core;

public sealed record FocusRegion(int X, int Y, int Width, int Height, string Note = "")
{
    public static FocusRegion? FromCorners(int width, int height, double x1, double y1, double x2, double y2)
    {
        if (width <= 0 || height <= 0 || !double.IsFinite(x1 + y1 + x2 + y2) || x1 == x2 || y1 == y2) return null;
        int x = (int)Math.Clamp(Math.Floor(Math.Min(x1, x2)), 0, width);
        int y = (int)Math.Clamp(Math.Floor(Math.Min(y1, y2)), 0, height);
        int right = (int)Math.Clamp(Math.Ceiling(Math.Max(x1, x2)), 0, width);
        int bottom = (int)Math.Clamp(Math.Ceiling(Math.Max(y1, y2)), 0, height);
        return x < right && y < bottom ? new(x, y, right - x, bottom - y) : null;
    }

    public FocusRegion Move(int dx, int dy, int width, int height) => this with
    {
        X = Math.Clamp(X + dx, 0, width - Width), Y = Math.Clamp(Y + dy, 0, height - Height)
    };

    public static string Describe(string name, int width, int height, IReadOnlyList<FocusRegion> regions)
    {
        if (regions.Count == 0) return "";
        if (regions.Count > 12 || regions.Any(r => r.X < 0 || r.Y < 0 || r.Width < 1 || r.Height < 1 ||
            width - r.Width < r.X || height - r.Height < r.Y || r.Note.Length > 500))
            throw new ArgumentException("Review the image region bounds and notes.");
        return JsonSerializer.Serialize(new
        {
            filename = name, width, height, origin = "top-left", bounds = "x,y,width,height",
            regions = regions.Select(r => new
            {
                pixels = new[] { r.X, r.Y, r.Width, r.Height },
                normalized = new[] { (double)r.X / width, (double)r.Y / height,
                    (double)r.Width / width, (double)r.Height / height },
                note = r.Note
            })
        });
    }
}

