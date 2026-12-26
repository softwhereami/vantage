using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using CodexControlCenter.Core;

namespace CodexControlCenter.App;

public partial class VaultPane
{
    private void ClearFilePreview()
    {
        if (MediaPreview.Content is LocalVideoPreview video) video.Close();
        MediaPreview.Content = null;
        MediaPreview.Visibility = MarkdownScroll.Visibility = MarkdownModeButton.Visibility = Visibility.Collapsed;
        MarkdownPreview.BodyText = "";
        MarkdownPreview.OpenLocalFile = null;
        MarkdownPreview.ResolveImage = null;
    }

    private void ShowMarkdown(VaultEntry entry)
    {
        MarkdownPreview.ResolveImage = reference =>
        {
            try
            {
                var media = workspace.ResolveMarkdownFile(entry, reference);
                return VaultWorkspace.IsImage(media) ? workspace.PathForMedia(media) : null;
            }
            catch (Exception error) when (IsVaultError(error)) { return null; }
        };
        MarkdownPreview.OpenLocalFile = (reference, _) => TryVaultAction(() =>
        {
            var media = workspace.ResolveMarkdownFile(entry, reference);
            if (VaultWorkspace.IsImage(media)) OpenVaultImage(media);
            else Reveal(media.RelativePath);
        });
        MarkdownPreview.BodyText = Preview.Text;
        MarkdownScroll.ScrollToHome();
        MarkdownScroll.Visibility = MarkdownModeButton.Visibility = Visibility.Visible;
        MarkdownModeButton.Content = "View source";
        Preview.Visibility = Visibility.Collapsed;
    }

    private void ToggleMarkdownMode(object sender, RoutedEventArgs e)
    {
        bool source = MarkdownScroll.Visibility == Visibility.Visible;
        MarkdownScroll.Visibility = Visible(!source);
        Preview.Visibility = Visible(source);
        MarkdownModeButton.Content = source ? "View Markdown" : "View source";
    }

    private void ShowMedia(VaultEntry entry) => TryVaultAction(() =>
    {
        MediaPreview.Visibility = Visibility.Visible;
        if (VaultWorkspace.IsVideo(entry))
        {
            MediaPreview.Content = new LocalVideoPreview(() => workspace.PathForMedia(entry),
                error => SetStatus(error ?? ""));
            return;
        }

        var path = workspace.PathForMedia(entry);
        var label = new TextBlock { Text = "Loading image…", TextWrapping = TextWrapping.Wrap };
        var button = new Button { Content = label, ToolTip = "Open full-size image", Padding = new Thickness(4) };
        System.Windows.Automation.AutomationProperties.SetName(button, "Open full-size image");
        button.Click += (_, _) => OpenVaultImage(entry);
        MediaPreview.Content = button;
        LoadImageAsync(button, label, path);
    });

    private async void LoadImageAsync(Button button, TextBlock status, string path)
    {
        var image = await Task.Run(() => ConversationPreview.LoadImage(path, 960));
        if (Dispatcher.HasShutdownStarted) return;
        await Dispatcher.InvokeAsync(() =>
        {
            if (!ReferenceEquals(MediaPreview.Content, button)) return;
            if (image is null)
            {
                status.Text = "This image could not be displayed.";
                button.IsEnabled = false;
            }
            else button.Content = new Image { Source = image, Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly };
        });
    }

    private void OpenVaultImage(VaultEntry entry) => TryVaultAction(() =>
    {
        if (Window.GetWindow(this) is { } owner &&
            !ConversationPreview.ShowFullImage(owner, workspace.PathForMedia(entry)))
            SetStatus("This image could not be displayed.");
    });
}
