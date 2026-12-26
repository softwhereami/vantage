using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace CodexControlCenter.App;

public partial class MainWindow
{
    private const string BrowserHome = "https://www.google.com/";

    private FrameworkElement CreateFirefoxWorkspace()
    {
        var layout = new DockPanel { Margin = new Thickness(12) };
        var chatTitle = new TextBlock { Style = (Style)FindResource("SectionLabel"), TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(2, 0, 0, 7) };
        chatTitle.SetBinding(TextBlock.TextProperty, new Binding("SelectedSession.Name")
        {
            StringFormat = "Firefox MCP · {0}", TargetNullValue = "Firefox MCP", FallbackValue = "Firefox MCP"
        });
        DockPanel.SetDock(chatTitle, Dock.Top);
        layout.Children.Add(chatTitle);
        var toolbar = new DockPanel { Margin = new Thickness(0, 0, 0, 7) };
        var reload = new Button { Content = "↻", ToolTip = "Refresh Firefox MCP", Margin = new Thickness(0, 0, 5, 0) };
        var go = new Button { Content = "Go", Margin = new Thickness(5, 0, 0, 0) };
        var external = new Button { Content = "Open externally", Margin = new Thickness(5, 0, 0, 0) };
        var snapshot = new Button { Content = "Snapshot", ToolTip = "Show accessibility UIDs", Margin = new Thickness(5, 0, 0, 0) };
        var click = new Button { Content = "Click UID", ToolTip = "Click an advertised accessibility UID", Margin = new Thickness(5, 0, 0, 0) };
        var fill = new Button { Content = "Fill UID", ToolTip = "Fill an advertised input UID", Margin = new Thickness(5, 0, 0, 0) };
        var address = new TextBox { FontFamily = (FontFamily)FindResource("TechFont"), MaxLength = 2048, ToolTip = "HTTP or HTTPS address", Text = BrowserHome };
        AutomationProperties.SetName(address, "Browser address");
        DockPanel.SetDock(go, Dock.Right); DockPanel.SetDock(external, Dock.Right); DockPanel.SetDock(snapshot, Dock.Right); DockPanel.SetDock(click, Dock.Right); DockPanel.SetDock(fill, Dock.Right);
        toolbar.Children.Add(reload); toolbar.Children.Add(external); toolbar.Children.Add(snapshot); toolbar.Children.Add(click); toolbar.Children.Add(fill); toolbar.Children.Add(go); toolbar.Children.Add(address);
        DockPanel.SetDock(toolbar, Dock.Top); layout.Children.Add(toolbar);
        var status = new TextBlock { Text = "Connecting to the selected chat’s Firefox MCP…", Margin = new Thickness(3, 2, 0, 6),
            TextWrapping = TextWrapping.Wrap, Foreground = (Brush)FindResource("Muted") };
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        DockPanel.SetDock(status, Dock.Top); layout.Children.Add(status);
        var screenshot = new Image { Stretch = Stretch.Uniform };
        layout.Children.Add(new ConsoleFrame { BorderBrush = (Brush)FindResource("FrameLine"), BorderThickness = new Thickness(1),
            Padding = new Thickness(4), Background = (Brush)FindResource("Canvas"), Child = screenshot });
        var busy = false;
        var generation = 0;
        CancellationTokenSource cancellation = new();
        void ResetView(bool clearImage)
        {
            generation++;
            busy = false;
            cancellation.Cancel();
            if (clearImage) screenshot.Source = null;
        }
        layout.Unloaded += (_, _) => ResetView(!_preferences.KeepBrowserOpen);
        layout.Loaded += async (_, _) =>
        {
            if (cancellation.IsCancellationRequested)
            {
                cancellation.Dispose();
                cancellation = new CancellationTokenSource();
            }
            await RefreshAsync(null);
        };
        _viewModel.PropertyChanged += async (_, change) =>
        {
            if (change.PropertyName == nameof(MainViewModel.SelectedSession))
            {
                ResetView(clearImage: true);
                if (layout.IsLoaded)
                {
                    cancellation.Dispose();
                    cancellation = new CancellationTokenSource();
                }
            }
            if (layout.IsVisible && change.PropertyName is nameof(MainViewModel.SelectedSession) or nameof(MainViewModel.IsConnectedToSelection))
                await RefreshAsync(null);
        };

        async Task RefreshAsync(string? target)
        {
            if (busy || cancellation.IsCancellationRequested) return;
            var stamp = ++generation; busy = true;
            status.Text = target is null ? "Reading the selected chat’s Firefox page…" : "Navigating Firefox MCP…";
            try
            {
                var data = await _viewModel.GetFirefoxViewAsync(target, cancellation.Token);
                if (stamp != generation) return;
                using var stream = new MemoryStream(data, false);
                var image = new BitmapImage(); image.BeginInit(); image.CacheOption = BitmapCacheOption.OnLoad;
                image.DecodePixelWidth = 1500; image.StreamSource = stream; image.EndInit(); image.Freeze();
                screenshot.Source = image;
                status.Text = "Shared chat Firefox MCP · screenshot refreshed.";
            }
            catch (OperationCanceledException) { }
            catch (Exception error) { if (stamp == generation) status.Text = $"Firefox MCP unavailable: {error.Message}"; }
            finally { if (stamp == generation) busy = false; }
        }

        async Task NavigateAsync()
        {
            var input = address.Text.Trim();
            if (!input.Contains("://", StringComparison.Ordinal)) input = "https://" + input;
            if (!TryBrowserAddress(input, out var uri)) { status.Text = "Enter an HTTP or HTTPS website address."; return; }
            await RefreshAsync(uri.AbsoluteUri);
        }
        go.Click += async (_, _) => await NavigateAsync();
        reload.Click += async (_, _) => await RefreshAsync(null);
        snapshot.Click += async (_, _) =>
        {
            var stamp = generation;
            try
            {
                var text = await _viewModel.GetFirefoxSnapshotAsync(cancellation.Token);
                if (stamp != generation) return;
                var snapshotText = new TextBox { Text = text, Height = 310, IsReadOnly = true, AcceptsReturn = true,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto };
                LocalDialog("Firefox accessibility snapshot", "Done", new StackPanel { Children = { snapshotText } }).ShowDialog();
            }
            catch (OperationCanceledException) { }
            catch (Exception error) { status.Text = $"Firefox interaction unavailable: {error.Message}"; }
        };
        click.Click += async (_, _) =>
        {
            var chat = _viewModel.SelectedSession?.Id;
            var field = new TextBox { MaxLength = 128 };
            var dialog = LocalDialog("Click Firefox element", "Click",
                new StackPanel { Children = { new TextBlock { Text = "Element ID from the accessibility snapshot" }, field } });
            var uid = dialog.ShowDialog() == true ? field.Text.Trim() : "";
            if (string.IsNullOrWhiteSpace(uid) || chat != _viewModel.SelectedSession?.Id) return;
            try { await _viewModel.InteractFirefoxAsync("click_by_uid", new { uid }, cancellation.Token); await RefreshAsync(null); }
            catch (OperationCanceledException) { }
            catch (Exception error) { status.Text = $"Firefox interaction failed: {error.Message}"; }
        };
        fill.Click += async (_, _) =>
        {
            var chat = _viewModel.SelectedSession?.Id;
            var uidField = new TextBox { MaxLength = 128, Margin = new Thickness(0, 0, 0, 8) };
            var valueField = new TextBox { MaxLength = 8000 };
            var dialog = LocalDialog("Fill Firefox element", "Fill", new StackPanel { Children =
                { new TextBlock { Text = "Element ID from the accessibility snapshot" }, uidField,
                  new TextBlock { Text = "Replacement text" }, valueField } });
            if (dialog.ShowDialog() != true || string.IsNullOrWhiteSpace(uidField.Text) || chat != _viewModel.SelectedSession?.Id) return;
            try { await _viewModel.InteractFirefoxAsync("fill_by_uid", new { uid = uidField.Text.Trim(), value = valueField.Text }, cancellation.Token); await RefreshAsync(null); }
            catch (OperationCanceledException) { }
            catch (Exception error) { status.Text = $"Firefox interaction failed: {error.Message}"; }
        };
        address.KeyDown += async (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; await NavigateAsync(); } };
        external.Click += (_, _) =>
        {
            var input = address.Text.Trim(); if (!input.Contains("://", StringComparison.Ordinal)) input = "https://" + input;
            if (!TryBrowserAddress(input, out var uri)) { status.Text = "Enter an HTTP or HTTPS website address."; return; }
            try { Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true }); }
            catch (Exception error) { status.Text = $"Could not open the default browser: {error.Message}"; }
        };
        return layout;
    }

    private static bool TryBrowserAddress(string input, out Uri uri)
    {
        if (Uri.TryCreate(input, UriKind.Absolute, out var address) && address.Scheme is "http" or "https" &&
            address.Host.Length > 0 && address.UserInfo.Length == 0) { uri = address; return true; }
        uri = null!; return false;
    }

    private FrameworkElement CreateCloudFallback()
    {
        var contents = new StackPanel { Width = 385, Margin = new Thickness(20), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        contents.Children.Add(new TextBlock { Text = "CLOUD DESKTOP / UNAVAILABLE", Style = (Style)FindResource("SectionLabel") });
        contents.Children.Add(new TextBlock { Text = "This chat doesn’t expose a cloud desktop to Vantage. If Codex started a cloud desktop, open that chat in Codex and choose Desktop.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 13), Foreground = (Brush)FindResource("Muted") });
        var open = new Button { Content = "Open Codex Cloud", HorizontalAlignment = HorizontalAlignment.Left };
        open.Click += (_, _) => { try { Process.Start(new ProcessStartInfo("https://chatgpt.com/codex") { UseShellExecute = true }); } catch (Exception error) { _viewModel.ReportStatus(error.Message); } };
        contents.Children.Add(open);
        return new ConsoleFrame
        {
            Child = contents, BorderBrush = (Brush)FindResource("FrameLine"), BorderThickness = new Thickness(1),
            Background = (Brush)FindResource("Recessed"), HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
    }
}
