using CodexControlCenter.Core;

namespace CodexControlCenter.App;

public sealed partial class MainViewModel
{
    private void RecordAcceptedPrompt(string threadId, string turnId, string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        AddObservation(new ActivityEvent($"{threadId}:accepted:{turnId}", threadId,
            "UserMessage", "You", text, DateTimeOffset.UtcNow, turnId, "Accepted prompt"));
    }

    private void RecordAcceptedImages(string threadId, string turnId, IReadOnlyList<ComposerImage> images)
    {
        var links = images.Select(image =>
            $"![Attached image](<{image.FilePath.Replace("%", "%25").Replace("<", "%3C").Replace(">", "%3E")}>)");
        var activity = new ActivityEvent($"{threadId}:images:{turnId}", threadId, "UserImages",
            images.Count == 1 ? "You attached an image" : $"You attached {images.Count} images",
            string.Join("\n", links), DateTimeOffset.UtcNow, turnId, "Vantage");
        AddObservation(activity);
        _ = PersistLocalAsync(activity);
    }

    private static bool IsDuplicateResponse(ActivityEvent candidate, IEnumerable<ActivityEvent> messages)
    {
        if (!candidate.Id.Contains(":item:msg_", StringComparison.Ordinal)) return false;
        var text = candidate.Detail.Trim();
        if (text.Length == 0) return false;
        return messages.Any(other => other.Id != candidate.Id && other.SessionId == candidate.SessionId
            && other.Kind == candidate.Kind && !other.Id.Contains(":item:msg_", StringComparison.Ordinal)
            && (other.Timestamp - candidate.Timestamp).Duration() < TimeSpan.FromSeconds(10)
            && (other.Detail.Trim() == text || text.StartsWith(other.Detail.Trim(), StringComparison.Ordinal)
                && other.Detail.Trim().Length >= 100));
    }
}
