using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using CodexControlCenter.Core;

namespace CodexControlCenter.App;

public sealed record ComposerImage(Guid Id, string Name, long Length, DateTime LastWriteUtc, string ContentHash,
    int PixelWidth = 0, int PixelHeight = 0, FocusRegion[]? Regions = null)
{
    internal const long MaxBytes = 16 * 1024 * 1024;
    internal static string Folder => Path.Combine(CodexPaths.AppData, "chat-images");
    internal string FilePath => Path.Combine(Folder, $"{Id:N}.png");

    internal string? VerifiedPath()
    {
        if (!MainWindow.IsSafeLocalFile(FilePath)) return null;
        try
        {
            var file = new FileInfo(FilePath);
            return file.Exists && file.Length == Length && file.LastWriteTimeUtc == LastWriteUtc ? FilePath : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { return null; }
    }

    internal FileStream LockReviewedImage()
    {
        var path = VerifiedPath() ?? throw new IOException("An image changed or is missing. Attach it again.");
        var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            if (stream.Length != Length || Convert.ToHexString(SHA256.HashData(stream)) != ContentHash)
                throw new IOException("An image changed since it was attached. Attach it again.");
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }
}

public partial class MainWindow
{
    private const int MaxDraftImages = 8;
    private readonly HashSet<string> _sendingImages = [];

    private ComposerImage[] DraftImages(string? chat) =>
        chat is null ? [] : _viewModel.ResumeFor(chat).Images ?? [];

    // WPF may disable its Paste command for non-text formats. Intercept only
    // files and images here so normal text paste still uses the native undo stack.
    private static string? ComposerPasteFormat(IDataObject data)
    {
        if (data.GetDataPresent(DataFormats.FileDrop, false)) return DataFormats.FileDrop;
        if (data.GetDataPresent(DataFormats.UnicodeText, true) || data.GetDataPresent(DataFormats.Text, true)) return null;
        return data.GetDataPresent(DataFormats.Bitmap, true) ? DataFormats.Bitmap : null;
    }

    private async Task PasteComposerMediaAsync(System.Windows.Input.KeyEventArgs e)
    {
        if (!PromptField.IsKeyboardFocusWithin || _viewModel.SelectedSession is not { IsSubagent: false } chat) return;
        try
        {
            if (Clipboard.GetDataObject() is not { } data) return;
            var format = ComposerPasteFormat(data);
            if (format == DataFormats.FileDrop && data.GetData(format,false) is string[] paths)
            {
                e.Handled = true;
                await AttachSelectionAsync(chat.Id, paths);
                return;
            }
            if (format == DataFormats.Bitmap && data.GetData(format,true) is BitmapSource image)
            {
                e.Handled = true;
                SaveComposerImage(chat.Id, "Clipboard screenshot", image);
            }
        }
        catch (Exception ex) when (ex is ExternalException or InvalidOperationException or NotSupportedException)
        {
            _viewModel.ReportStatus("Clipboard unavailable. Try pasting again.");
            e.Handled = true;
        }
    }

    private void AddImageFiles(string chat, IEnumerable<string> paths)
    {
        var failures = 0;
        foreach (var path in paths)
        {
            if (DraftImages(chat).Length >= MaxDraftImages)
            {
                _viewModel.ReportStatus($"A draft can hold up to {MaxDraftImages} images.");
                return;
            }
            var bitmap = IsImageFile(path) && IsSafeLocalFile(path)
                ? ConversationPreview.LoadImage(path, 0, ComposerImage.MaxBytes) : null;
            if (bitmap is null || !SaveComposerImage(chat, Path.GetFileName(path), bitmap)) failures++;
        }
        if (failures > 0) _viewModel.ReportStatus($"{failures} image(s) could not be attached. Use a local image under 16 MiB and 24 megapixels.");
    }

    private bool SaveComposerImage(string chat, string name, BitmapSource bitmap)
    {
        var images = DraftImages(chat);
        if (images.Length >= MaxDraftImages || (long)bitmap.PixelWidth * bitmap.PixelHeight > ConversationPreview.MaxPixels)
        {
            _viewModel.ReportStatus($"Attach up to {MaxDraftImages} images, each at most 24 megapixels.");
            return false;
        }

        try
        {
            // Encode pixels only, so preview and submission use the same snapshot.
            using var encoded = new MemoryStream();
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap, null, null, null));
            encoder.Save(encoded);
            if (encoded.Length > ComposerImage.MaxBytes)
            {
                _viewModel.ReportStatus("The saved PNG exceeds 16 MiB.");
                return false;
            }
            Directory.CreateDirectory(ComposerImage.Folder);
            if (!IsSafeLocalPath(ComposerImage.Folder))
                throw new IOException("The image store points to a redirected location.");
            encoded.Position = 0;
            var hash = Convert.ToHexString(SHA256.HashData(encoded));
            var image = new ComposerImage(Guid.NewGuid(), name, encoded.Length, default, hash, bitmap.PixelWidth, bitmap.PixelHeight);
            using (var stream = new FileStream(image.FilePath, FileMode.CreateNew, FileAccess.Write))
            {
                encoded.Position = 0;
                encoded.CopyTo(stream);
            }
            image = image with { LastWriteUtc = File.GetLastWriteTimeUtc(image.FilePath) };
            _viewModel.SetDraftImages(chat, [.. images, image]);
            RefreshDraftImages(chat);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ExternalException)
        {
            _viewModel.ReportStatus("Could not save the image in this account’s local attachment folder.");
            return false;
        }
    }

    private void RefreshDraftImages(string chat)
    {
        if (_viewModel.SelectedSession?.Id != chat) return;
        UpdateComposerImages();
        UpdateAttachmentsLabel();
        UpdateComposer();
    }

    private void RemoveDraftImage(string chat, ComposerImage image)
    {
        if (_sendingImages.Contains(chat))
        {
            _viewModel.ReportStatus("Wait for Codex to confirm the current submission.");
            return;
        }
        _viewModel.SetDraftImages(chat, DraftImages(chat).Where(item => item.Id != image.Id).ToArray());
        // Keep the snapshot available if an earlier request reached Codex without acknowledgement.
        RefreshDraftImages(chat);
    }

    private void UpdateComposerImages()
    {
        ComposerImageList.Children.Clear();
        if (_viewModel.SelectedSession is not { } chat) return;
        foreach (var image in DraftImages(chat.Id))
            ComposerImageList.Children.Add(ComposerImageCard(chat.Id, image, 88, () => RemoveDraftImage(chat.Id, image)));
    }

    private void EditImageRegions(string chat, ComposerImage image, Action? changed)
    {
        if (_sendingImages.Contains(chat) || _viewModel.SelectedSession?.Id != chat) return;
        var bitmap = image.VerifiedPath() is { } path ? ConversationPreview.LoadImage(path, 0) : null;
        if (bitmap is null) { _viewModel.ReportStatus("Image unavailable. Attach it again."); return; }
        var viewer = new ImageFocusWindow(OwnedWindows.OfType<Window>().FirstOrDefault(w => w.IsActive) ?? this,
            image.Name, bitmap, image.Regions ?? []);
        if (viewer.ShowDialog() != true || _viewModel.SelectedSession?.Id != chat) return;
        var saved = image with { PixelWidth = bitmap.PixelWidth, PixelHeight = bitmap.PixelHeight, Regions = viewer.Result };
        _viewModel.SetDraftImages(chat, DraftImages(chat).Select(x => x.Id == image.Id ? saved : x).ToArray());
        RefreshDraftImages(chat);
        changed?.Invoke();
    }

    private static string WithImageRegions(string text, IEnumerable<ComposerImage> images)
    {
        var metadata = images.Where(x => x.Regions is { Length: > 0 })
            .Select(x => FocusRegion.Describe(x.Name, x.PixelWidth, x.PixelHeight, x.Regions!)).ToArray();
        return metadata.Length == 0 ? text : text + "\n\nImage focus regions (original pixels and normalized bounds)\n"
            + string.Join("\n", metadata);
    }

    private FrameworkElement ComposerImageCard(string chat, ComposerImage image, int size, Action remove, Action? changed = null)
    {
        var card = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(4, 3, 6, 3) };
        var stack = new StackPanel();
        stack.Children.Add(new InlineImageButton(image.Name, "Open image · edit focus regions", size, size,
            image.VerifiedPath, () => EditImageRegions(chat, image, changed), () => RevealSafeLocalFile(image.VerifiedPath())));
        if (image.Regions is { Length: > 0 } boxes)
            stack.Children.Add(new TextBlock { Text = $"{boxes.Length} REGION{(boxes.Length == 1 ? "" : "S")}", FontSize = 11,
                ToolTip = FocusRegion.Describe(image.Name, image.PixelWidth, image.PixelHeight, boxes) });
        card.Children.Add(stack);
        var button = new Button { Content = "×", ToolTip = $"Remove {image.Name}", VerticalAlignment = VerticalAlignment.Top };
        AutomationProperties.SetName(button, $"Remove {image.Name}");
        button.Click += (_, _) => remove();
        card.Children.Add(button);
        return card;
    }
}
