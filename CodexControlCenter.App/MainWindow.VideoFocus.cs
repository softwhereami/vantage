using System.IO;
using System.Windows;
using CodexControlCenter.Core;

namespace CodexControlCenter.App;

public partial class MainWindow
{
    private void AddVideoReference(string chat, string path)
    {
        if (!IsSafeLocalFile(path)) { _viewModel.ReportStatus("Select a regular local video file."); return; }
        var dialog = NewVideoFocusWindow(chat, path, null);
        if (dialog.ShowDialog() == true && dialog.Result is { } result && _viewModel.SelectedSession?.Id == chat &&
            !ContextWorkspace.AttachVideo(result))
            _viewModel.ReportStatus("The draft is full. Remove an attachment and try again.");
    }

    private void EditVideoReference(string chat, ContextEntry entry)
    {
        if (entry.Video is not { } video || !IsSafeLocalFile(video.Path))
        { _viewModel.ReportStatus("Video unavailable. Attach it again."); return; }
        if (!VideoUnchanged(video))
        { _viewModel.ReportStatus("Video changed. Attach it again."); return; }
        var dialog = NewVideoFocusWindow(chat, video.Path, video);
        if (dialog.ShowDialog() == true && dialog.Result is { } result && _viewModel.SelectedSession?.Id == chat)
            ContextWorkspace.SetVideo(entry.Id, result);
    }

    private static bool VideoUnchanged(VideoFocusSelection video)
    {
        try
        {
            var file = new FileInfo(video.Path);
            return IsSafeLocalFile(video.Path) && file.Exists && file.Length == video.Length && file.LastWriteTimeUtc == video.LastWriteUtc;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
    }

    private static async Task<bool> VideoUnchangedAsync(VideoFocusSelection video)
    {
        if (!VideoUnchanged(video) || string.IsNullOrWhiteSpace(video.ContentHash)) return false;
        try
        {
            var hash = await Task.Run(() => VideoFocusSelection.Fingerprint(video.Path, video.Length, video.LastWriteUtc));
            return VideoUnchanged(video) && string.Equals(hash, video.ContentHash, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { return false; }
    }

    private VideoFocusWindow NewVideoFocusWindow(string chat, string path, VideoFocusSelection? previous) =>
        new(OwnedWindows.OfType<Window>().FirstOrDefault(w => w.IsActive) ?? this, path, previous,
            (name, image) => _viewModel.SelectedSession?.Id == chat && SaveComposerImage(chat, name, image));
}
