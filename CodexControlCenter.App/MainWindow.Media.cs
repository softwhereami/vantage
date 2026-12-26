using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace CodexControlCenter.App;

public partial class MainWindow
{
    internal static bool IsImageFile(string path) => Path.GetExtension(path).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".bmp" or ".gif" or ".webp";
    private static bool IsVideoFile(string path) => Path.GetExtension(path).ToLowerInvariant() is ".mp4" or ".wmv" or ".mov" or ".webm" or ".avi";
    private static bool IsEditorFile(string path) => Path.GetExtension(path).ToLowerInvariant() is
        ".cs" or ".java" or ".js" or ".jsx" or ".ts" or ".tsx" or ".json" or ".css" or ".html" or ".htm" or ".py" or ".rs" or ".go" or ".c" or ".h" or ".cpp" or ".hpp" or ".md" or ".xml" or ".yml" or ".yaml" or ".toml" or ".txt" or ".ps1" or ".gradle" or ".properties" or ".sh" or ".sql" or ".xaml" or ".csproj";

    private string? ResolvePreviewFile(string file)
    {
        var root = _viewingAgent?.WorkingDirectory ?? _viewModel.SelectedSession?.WorkingDirectory;
        if (_viewModel.ProjectDirectory is { } project && IsLocalAttachmentPath(project) &&
            TryProjectFile(file, root, out var path) && IsSafeLocalFile(path)) return path;
        return IsManagedChatImage(file) && IsSafeLocalFile(file) ? file : null;
    }

    private async Task OpenLocalMediaAsync(string file, int line = 1, bool revealUnsupported = false)
    {
        var chat = _viewModel.SelectedSession?.Id;
        var root = _viewModel.ProjectDirectory;
        bool StillCurrent() => _viewModel.SelectedSession?.Id == chat && _viewModel.ProjectDirectory == root;
        if (!TryProjectFile(file, _viewModel.ProjectDirectory, out var path))
        {
            _viewModel.ReportStatus("This file is unavailable in the selected project.");
            return;
        }
        if (IsEditorFile(path))
        {
            FollowFiles.IsChecked = false;
            ShowTool(EditorTab);
            ShowNavigation(filesOnly: true);
            await EditorPaneControl.OpenFileAsync(path, line, StillCurrent);
            return;
        }
        if (IsImageFile(path))
        {
            OpenImageViewer(path);
            return;
        }
        if (IsVideoFile(path))
        {
            var window = NewMediaWindow(path);
            var media = new MediaElement { Source = new Uri(path), LoadedBehavior = MediaState.Manual,
                UnloadedBehavior = MediaState.Stop, Stretch = Stretch.Uniform };
            var panel = new DockPanel();
            var controls = new StackPanel { Orientation = Orientation.Horizontal };
            var play = new Button { Content = "Play / pause" };
            var playing = false;
            play.Click += (_, _) => { if (playing) media.Pause(); else media.Play(); playing = !playing; };
            controls.Children.Add(play);
            DockPanel.SetDock(controls, Dock.Bottom);
            panel.Children.Add(controls);
            panel.Children.Add(media);
            window.Content = panel;
            if (revealUnsupported)
                media.MediaFailed += (_, _) =>
                {
                    window.Close();
                    if (StillCurrent()) OpenProjectLocationInExplorer(path);
                };
            window.Closed += (_, _) => media.Close();
            window.Show();
            return;
        }
        if (revealUnsupported ||
            Path.GetExtension(path).ToLowerInvariant() is not (".pdf" or ".docx" or ".xlsx" or ".pptx" or ".csv" or ".zip" or ".ogg" or ".mp3" or ".wav"))
        {
            OpenProjectLocationInExplorer(path);
            return;
        }
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        { _viewModel.ReportStatus("Windows could not open this file."); }
    }

    private Window NewMediaWindow(string path) => new()
    {
        Owner = this, Title = Path.GetFileName(path), Width = 800, Height = 580,
        WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = Brushes.Black
    };

    private void OpenImageViewer(string path)
    {
        if (!ConversationPreview.ShowFullImage(this, path))
            _viewModel.ReportStatus("This image is missing or could not be displayed.");
    }

    private static bool IsManagedChatImage(string path) =>
        string.Equals(Path.GetDirectoryName(path), ComposerImage.Folder, StringComparison.OrdinalIgnoreCase) &&
        Path.GetExtension(path).Equals(".png", StringComparison.OrdinalIgnoreCase) &&
        Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out _);

    internal static bool IsSafeLocalFile(string path) => IsSafeLocalPath(path) && File.Exists(path);

    internal static bool IsSafeLocalPath(string path)
    {
        try
        {
            if (!IsLocalAttachmentPath(path)) return false;
            path = Path.GetFullPath(path);
            var root = Path.GetPathRoot(path)!;
            var current = root;
            foreach (var part in Path.GetRelativePath(root, path).Split(Path.DirectorySeparatorChar))
            {
                current = Path.Combine(current, part);
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return false;
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { return false; }
    }

    private void RevealSafeLocalFile(string? path)
    {
        try
        {
            if (path is not null && IsSafeLocalFile(path)) { RevealInExplorer(path); return; }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { }
        _viewModel.ReportStatus("This attachment is unavailable as a local file.");
    }

    private void OpenProjectInExplorer_Click(object sender, RoutedEventArgs e)
    {
        var selected = ExplorerTree.SelectedItem as ProjectNode;
        var root = _viewModel.ProjectDirectory;
        if (root is null) return;
        var path = selected is { IsPlaceholder: false } ? selected.FullPath : root;
        OpenProjectLocationInExplorer(path);
    }

    private void OpenProjectLocationInExplorer(string path)
    {
        var root = _viewModel.ProjectDirectory;
        if (root is null) return;
        try
        {
            var relative = Path.GetRelativePath(root, Path.GetFullPath(path));
            if (Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)) return;
            var current = root;
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return;
            foreach (var part in relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
            {
                current = Path.Combine(current, part);
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return;
            }
            RevealInExplorer(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or ArgumentException)
        { _viewModel.ReportStatus("Windows could not open this location."); }
    }

    private void RevealExternalChatFile(string file)
    {
        try
        {
            // Local absolute paths can be reviewed explicitly. A sandbox or network URL is not a Windows artifact.
            if (IsLocalAttachmentPath(file))
            {
                var path = Path.GetFullPath(file);
                var root = Path.GetPathRoot(path)!;
                var current = root;
                foreach (var segment in Path.GetRelativePath(root, path).Split(Path.DirectorySeparatorChar))
                {
                    current = Path.Combine(current, segment);
                    if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                        throw new IOException("This attachment points to a redirected location.");
                }
                if (File.Exists(path))
                {
                    if (WorkbenchDialogChrome.Confirm(this, "Reveal attachment",
                        $"This file is outside the project. Show it in File Explorer?\n\n{path}", "Show in Explorer"))
                        RevealInExplorer(path);
                    return;
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or ArgumentException)
        {
            // A stale artifact or an unsupported location should never be opened through a shell fallback.
        }
        _viewModel.ReportStatus("This attachment is unavailable as a local file.");
    }

    private static bool IsLocalAttachmentPath(string path) =>
        path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] is '\\' or '/' &&
        !path[2..].Contains(':') && path.IndexOfAny(['"', '\r', '\n', '\0']) < 0 &&
        new DriveInfo(path[..1]).DriveType == DriveType.Fixed;

    private static void RevealInExplorer(string path)
    {
        var info = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"))
        {
            UseShellExecute = false
        };
        // Explorer expects the path quoted separately from its /select switch.
        if (File.Exists(path)) info.Arguments = $"/select,\"{path}\"";
        else if (Directory.Exists(path)) info.ArgumentList.Add(path);
        else return;
        using var explorer = Process.Start(info);
    }
}

internal static class ConversationPreview
{
    internal const long MaxPixels = 24_000_000;

    internal static bool ShowFullImage(Window owner, string path)
    {
        var bitmap = MainWindow.IsSafeLocalFile(path) ? LoadImage(path, 0) : null;
        if (bitmap is null) return false;
        new ImageFocusWindow(owner, Path.GetFileName(path), bitmap).ShowDialog();
        return true;
    }
    internal static BitmapSource? LoadImage(string path, int width, long maxBytes = 32 * 1024 * 1024)
    {
        try
        {
            using var stream = File.OpenRead(path);
            if (stream.Length > maxBytes) return null;
            var frame = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None).Frames[0];
            if ((long)frame.PixelWidth * frame.PixelHeight > MaxPixels) return null;
            var scale = width > 0 && Math.Max(frame.PixelWidth, frame.PixelHeight) > width;
            stream.Position = 0;
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            if (scale && frame.PixelWidth >= frame.PixelHeight) bitmap.DecodePixelWidth = width;
            if (scale && frame.PixelHeight > frame.PixelWidth) bitmap.DecodePixelHeight = width;
            bitmap.StreamSource = stream;
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException
            or System.Runtime.InteropServices.ExternalException or InvalidOperationException or FileFormatException)
        { return null; }
    }
}
