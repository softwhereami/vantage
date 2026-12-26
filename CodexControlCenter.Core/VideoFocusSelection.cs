using System.Text.Json;

namespace CodexControlCenter.Core;

// A reference and its timing are local draft state. The video itself is not uploaded.
public sealed record VideoFocusSelection(string Path, long Length, DateTime LastWriteUtc,
    double DurationSeconds, double StartSeconds, double EndSeconds, string Note, int PixelWidth = 0, int PixelHeight = 0, FocusRegion[]? Regions = null)
{
    public string Describe()
    {
        if (string.IsNullOrWhiteSpace(Path) || !double.IsFinite(DurationSeconds) || DurationSeconds <= 0 ||
            !double.IsFinite(StartSeconds) || !double.IsFinite(EndSeconds) || StartSeconds < 0 ||
            EndSeconds < StartSeconds || EndSeconds > DurationSeconds || Note.Length > 500)
            throw new ArgumentException("Review the video interval and note.");
        var focus = Regions is { Length: > 0 } ? FocusRegion.Describe(System.IO.Path.GetFileName(Path), PixelWidth, PixelHeight, Regions) : null;
        return "Video reference only. The video itself is not attached or transmitted. " + JsonSerializer.Serialize(new
        {
            filename = System.IO.Path.GetFileName(Path),
            focus = focus is null ? (JsonElement?)null : JsonSerializer.Deserialize<JsonElement>(focus),
            applies_to = StartSeconds == EndSeconds ? "timestamp" : "entire interval, static rectangle",
            start_seconds = StartSeconds, end_seconds = EndSeconds,
            duration_seconds = DurationSeconds, note = Note
        });
    }
}
