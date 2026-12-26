using System.IO;
using System.Windows;
using System.Windows.Controls;
using CodexControlCenter.Core;

namespace CodexControlCenter.App;

public partial class MainWindow
{
    private async Task PreviewRecordedUndoAsync(ActivityEvent item, string recordedPath, string diff)
    {
        void Status(string message) => _viewModel.ReportStatus(message);
        if (item.Kind != "FileChange" || !_viewModel.IsThreadInSelectedChat(item.SessionId) ||
            _viewModel.SelectedSession is not { } session) return;
        if (_viewModel.HasActiveControlWork) { Status("Wait for active Codex work to finish before undoing a file change."); return; }
        if (item.Detail.Length >= 16384 || diff.Contains("[redacted]", StringComparison.Ordinal) ||
            !RecordedFileChange.From(item).Any(change => change.Path == recordedPath && change.Diff == diff && change.CanPreviewUndo))
        {
            Status("Undo requires a complete recorded update for an existing file.");
            return;
        }
        bool SafePath(out string path)
        {
            path = "";
            if (!TryProjectFile(recordedPath, session.WorkingDirectory, out var candidate) ||
                _viewModel.ProjectDirectory is not { } root) return false;
            var relative = Path.GetRelativePath(root, candidate);
            var parts = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (parts.Any(part => part.Equals(".git", StringComparison.OrdinalIgnoreCase) ||
                part.Equals(".ssh", StringComparison.OrdinalIgnoreCase) ||
                part.Equals(".codex", StringComparison.OrdinalIgnoreCase) ||
                part.Equals(".env", StringComparison.OrdinalIgnoreCase) ||
                part.StartsWith(".env.", StringComparison.OrdinalIgnoreCase) ||
                part.Equals("credentials", StringComparison.OrdinalIgnoreCase) ||
                part.EndsWith(".pem", StringComparison.OrdinalIgnoreCase) ||
                part.EndsWith(".key", StringComparison.OrdinalIgnoreCase))) return false;
            try
            {
                for (var directory = new DirectoryInfo(root); directory is not null; directory = directory.Parent)
                    if ((directory.Attributes & FileAttributes.ReparsePoint) != 0) return false;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
            path = candidate;
            return true;
        }
        if (!SafePath(out var path)) { Status("This file is outside the supported project paths."); return; }
        if (EditorPaneControl.IsPathOpen(path)) { Status("Close this file in the editor before undoing its recorded change."); return; }
        try
        {
            var files = new EditorFileService();
            var opened = await files.OpenAsync(path);
            if (!RecordedFileUndo.TryCreate(opened.Text, diff, out var restored, out var error))
            { Status(error); return; }
            if (restored.Length > 5_000_000) { Status("The restored file exceeds the editor limit."); return; }
            var preview = new TextBox { Text = RecordedFileUndo.PreviewReverse(diff), IsReadOnly = true, AcceptsReturn = true,
                AcceptsTab = true, Height = 250, Width = 520, TextWrapping = TextWrapping.NoWrap,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto };
            var dialog = LocalDialog("Undo recorded file change", "Apply undo", new StackPanel
            {
                Children =
                {
                    new TextBlock { Text = path, TextWrapping = TextWrapping.Wrap },
                    new TextBlock { Text = "Preview the lines this undo will add and remove.",
                        TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 8) },
                    preview
                }
            });
            if (dialog.ShowDialog() != true) return;
            if (_viewModel.HasActiveControlWork || !_viewModel.IsThreadInSelectedChat(item.SessionId) || !SafePath(out var checkedPath) ||
                !string.Equals(path, checkedPath, StringComparison.OrdinalIgnoreCase) || EditorPaneControl.IsPathOpen(path))
            { Status("The project or editor state changed. Undo was canceled."); return; }
            var result = await files.SaveAsync(opened, restored);
            Status(result.Outcome == SaveOutcome.Saved ? "Recorded file change undone." :
                "Undo was not saved. The file changed or is unavailable.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        { Status($"Could not undo recorded change: {ex.Message}"); }
    }
}
