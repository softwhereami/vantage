using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace CodexControlCenter.App;

internal static class WorkbenchDialogChrome
{
    internal static bool Confirm(Window? owner, string title, string message, string action) =>
        Show(owner, title, message, action, defaultAction: false);

    internal static void Notice(Window? owner, string title, string message) =>
        Show(owner, title, message, "Done", defaultAction: true);

    private static bool Show(Window? owner, string title, string message, string action, bool defaultAction)
    {
        var dialog = new Window
        {
            Owner = owner?.IsVisible == true ? owner : null, Title = title, Width = 416,
            ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = owner?.IsVisible == true ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen
        };
        var accept = new Button
        {
            Content = action, IsDefault = defaultAction, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 14, 0, 0), Style = (Style)Application.Current.FindResource("PrimaryButton")
        };
        accept.Click += (_, _) => dialog.DialogResult = true;
        SetContent(dialog, new StackPanel
        {
            Margin = new Thickness(16, 12, 16, 16),
            Children = { new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap }, accept }
        });
        return dialog.ShowDialog() == true;
    }

    internal static void SetContent(Window dialog, UIElement body)
    {
        var caption = new WorkbenchTitleBar();
        var frame = new DockPanel();
        DockPanel.SetDock(caption, Dock.Top);
        frame.Children.Add(caption);
        frame.Children.Add(body);
        dialog.Background = (Brush)Application.Current.FindResource("Panel");
        dialog.Foreground = (Brush)Application.Current.FindResource("Ink");
        dialog.Content = new ConsoleFrame
        {
            Child = frame, Background = dialog.Background,
            CornerRadius = new CornerRadius(0), BorderThickness = new Thickness(1),
            BorderBrush = (Brush)Application.Current.FindResource("Line")
        };
        dialog.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape || Keyboard.FocusedElement is ComboBox { IsDropDownOpen: true }) return;
            e.Handled = true;
            dialog.Close();
        };
    }
}
