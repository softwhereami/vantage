using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace CodexControlCenter.App;

internal sealed class InlineImageButton : Button
{
    private readonly Func<string?> _resolve;
    private readonly string _description;
    private readonly int _decodeSize;
    private ScrollViewer? _viewport;
    private bool _loading;

    internal InlineImageButton(string label, string reference, int width, int height,
        Func<string?> resolve, Action open, Action? reveal)
    {
        _description = label;
        _resolve = resolve;
        _decodeSize = Math.Max(width, height) * 2;
        Width = width;
        Height = height;
        Background = Brushes.Transparent;
        BorderThickness = Padding = new Thickness(0);
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        VerticalContentAlignment = VerticalAlignment.Stretch;
        SetResourceReference(ForegroundProperty, "Muted");
        ToolTip = $"{label}\n{reference}";
        AutomationProperties.SetName(this, $"Open image: {label}");
        Content = Placeholder($"Image · {label}");
        Click += (_, _) => open();
        if (reveal is not null)
        {
            var item = new MenuItem { Header = "Show in File Explorer" };
            item.Click += (_, _) => reveal();
            ContextMenu = new ContextMenu { Items = { item } };
        }
        Loaded += (_, _) =>
        {
            if (_loading) return;
            DetachViewport();
            for (var ancestor = VisualTreeHelper.GetParent(this); ancestor is not null; ancestor = VisualTreeHelper.GetParent(ancestor))
            {
                if (ancestor is not ScrollViewer { Name: "TranscriptScroll" or "MarkdownScroll" } scroll) continue;
                _viewport = scroll;
                scroll.ScrollChanged += ViewportChanged;
                break;
            }
            Dispatcher.InvokeAsync(TryLoad, DispatcherPriority.Loaded);
        };
        Unloaded += (_, _) => DetachViewport();
    }

    private static TextBlock Placeholder(string label) => new() { Text = label, TextWrapping = TextWrapping.Wrap };

    private void ViewportChanged(object sender, ScrollChangedEventArgs e) => TryLoad();

    private void DetachViewport()
    {
        if (_viewport is not null) _viewport.ScrollChanged -= ViewportChanged;
        _viewport = null;
    }

    private async void TryLoad()
    {
        if (_loading || !IsLoaded) return;
        if (_viewport is { } scroll)
        {
            // Removing a document detaches its visuals before WPF raises Unloaded.
            if (!scroll.IsAncestorOf(this))
            {
                DetachViewport();
                return;
            }
            var location = TransformToAncestor(scroll).Transform(new Point(0, 0));
            if (location.Y + ActualHeight < 0 || location.Y > scroll.ActualHeight) return;
        }
        _loading = true;
        DetachViewport();
        var path = _resolve();
        var bitmap = path is null ? null : await Task.Run(() => ConversationPreview.LoadImage(path, _decodeSize));
        Content = bitmap is null
            ? Placeholder($"Image unavailable locally\n{_description}")
            : new Image { Source = bitmap, Stretch = Stretch.Uniform };
    }
}
