using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using CodexControlCenter.Core;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;

namespace CodexControlCenter.App;

public partial class TerminalSessionPane : UserControl, IAsyncDisposable
{
    private const string TerminalPage = "https://codex-terminal.local/terminal.html";
    private PseudoConsoleHost? _host;
    private Task? _initialization;
    private Task _closingShell = Task.CompletedTask;
    private TaskCompletionSource _pageReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private string? _activeDirectory;
    private bool _opened, _disposed;
    private int _request, _cols = 80, _rows = 24;
    private int _fontSize = 14, _scrollback = 3000;
    private bool _blink = true;
    private string _cursor = "block", _background = "#080D10", _foreground = "#DCE8E7", _accent = "#7CC5CC";

    public void Configure(int fontSize, int scrollback, bool blink, string cursor, string background, string foreground, string accent)
    {
        _fontSize = fontSize;
        _scrollback = scrollback;
        _blink = blink;
        _cursor = cursor;
        _background = background;
        _foreground = foreground;
        _accent = accent;
        if (_pageReady.Task.IsCompletedSuccessfully && !_disposed) ApplySettings();
    }

    private void ApplySettings() => Post(new
    {
        type = "configure", fontSize = _fontSize, scrollback = _scrollback,
        blink = _blink, cursor = _cursor, background = _background, foreground = _foreground, accent = _accent
    });

    public string WorkingDirectory { get; set; } = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    public bool HasRunningProcess => _host is not null || !_closingShell.IsCompleted;

    public TerminalSessionPane()
    {
        InitializeComponent();
        if (File.Exists(Path.Combine(Environment.SystemDirectory, "wsl.exe")))
            ShellChoice.Items.Add(new ComboBoxItem { Content = "WSL" });
    }

    public void SetWorkingDirectory(string directory) => WorkingDirectory = directory;

    public Task OpenAsync()
    {
        if (_opened || _disposed) return Task.CompletedTask;
        _opened = true;
        var directory = Directory.Exists(WorkingDirectory) ? WorkingDirectory
            : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return StartShellAsync(directory);
    }

    public Task OpenInPathAsync(string path)
    {
        if (_disposed) return Task.CompletedTask;
        var directory = Directory.Exists(path) ? Path.GetFullPath(path)
            : File.Exists(path) ? Path.GetDirectoryName(Path.GetFullPath(path)) : null;
        if (directory is null)
        {
            TerminalStatus.Text = "The selected file or folder is unavailable.";
            return Task.CompletedTask;
        }

        _opened = true;
        WorkingDirectory = directory;
        return StartShellAsync(directory);
    }

    private async Task StartShellAsync(string directory)
    {
        var request = ++_request;
        var (executable, options) = SelectedShell();
        CancelButton.IsEnabled = true;
        TerminalStatus.Text = "Opening terminal…";
        CloseShell();
        _activeDirectory = directory;

        try
        {
            await _closingShell;
            if (_disposed || _request != request) return;
            if (_initialization is null || _initialization.IsFaulted || _initialization.IsCanceled)
                _initialization = InitializeAsync();
            await _initialization;
            if (_disposed || _request != request) return;

            var current = new PseudoConsoleHost();
            current.Output += data => Dispatcher.Invoke(() =>
            {
                if (_host == current) Post(new { type = "output", data });
            });
            current.Ended += code => Dispatcher.BeginInvoke(() =>
            {
                if (_host == current)
                    Stop(code is null or 0 ? "Shell exited." : $"Shell exited with code 0x{code:X8}.");
            });
            _host = current;
            Post(new { type = "reset" });
            current.Start(executable, directory, _cols, _rows, options);
            TerminalStatus.Text = directory;
            Post(new { type = "focus" });
        }
        catch (Exception ex)
        {
            if (!_disposed && _request == request) Stop($"Could not open terminal: {ex.Message}");
        }
    }

    private async Task InitializeAsync()
    {
        var assets = Path.Combine(AppContext.BaseDirectory, "EditorWeb");
        if (!File.Exists(Path.Combine(assets, "terminal.html"))) throw new FileNotFoundException("Terminal assets are missing.");
        if (TerminalView.CoreWebView2 is null)
        {
            var environment = await CoreWebView2Environment.CreateAsync(userDataFolder: Path.Combine(CodexPaths.AppData, "WebView2"));
            if (_disposed) return;
            await TerminalView.EnsureCoreWebView2Async(environment);
            HardwarePanel.TrackWebView(TerminalView);
            if (_disposed) return;
            var web = TerminalView.CoreWebView2!;
            web.Settings.AreDevToolsEnabled = false;
            web.Settings.AreDefaultContextMenusEnabled = false;
            web.Settings.AreBrowserAcceleratorKeysEnabled = false;
            web.Settings.IsStatusBarEnabled = false;
            web.NavigationStarting += (_, e) => { if (e.Uri != TerminalPage) e.Cancel = true; };
            web.NewWindowRequested += (_, e) => e.Handled = true;
            web.PermissionRequested += (_, e) => e.State = CoreWebView2PermissionState.Deny;
            web.DownloadStarting += (_, e) => e.Cancel = true;
            web.WebMessageReceived += ReceiveMessage;
            web.SetVirtualHostNameToFolderMapping("codex-terminal.local", assets, CoreWebView2HostResourceAccessKind.DenyCors);
        }

        _pageReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TerminalView.CoreWebView2!.Navigate(TerminalPage);
        await _pageReady.Task.WaitAsync(TimeSpan.FromSeconds(15));
    }

    private void ReceiveMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (_disposed || e.Source != TerminalPage) return;
        try
        {
            using var json = JsonDocument.Parse(e.WebMessageAsJson);
            var root = json.RootElement;
            var type = root.GetProperty("type").GetString();
            if (type is "ready" or "resize")
            {
                _cols = Math.Clamp(root.GetProperty("cols").GetInt32(), 1, 500);
                _rows = Math.Clamp(root.GetProperty("rows").GetInt32(), 1, 300);
                _host?.Resize(_cols, _rows);
                if (type == "ready")
                {
                    ApplySettings();
                    _pageReady.TrySetResult();
                }
            }
            else if (type == "input" && _host is { } current && !current.Send(root.GetProperty("data").GetString() ?? ""))
                TerminalStatus.Text = "Terminal input was too large or the buffer was full.";
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException) { }
    }

    private (string Path, string Options) SelectedShell() => ShellChoice.SelectedIndex switch
    {
        1 => (Path.Combine(Environment.SystemDirectory, "cmd.exe"), ""),
        2 => (Path.Combine(Environment.SystemDirectory, "wsl.exe"), ""),
        _ => (Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"), PseudoConsoleHost.WindowsPowerShellOptions)
    };

    public event Action? ShellLabelChanged;
    public string ShellLabel => ShellChoice.SelectedIndex switch { 1 => "CMD", 2 => "WSL", _ => "POWERSHELL" };

    private async void ShellChoice_Changed(object sender, SelectionChangedEventArgs e)
    {
        ShellLabelChanged?.Invoke();
        if (_opened && !_disposed && ShellChoice.SelectedIndex >= 0)
            await StartShellAsync(_activeDirectory ?? WorkingDirectory);
    }

    private async void ChooseFile_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { InitialDirectory = _activeDirectory ?? WorkingDirectory, AddToRecent = false };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true) await OpenInPathAsync(dialog.FileName);
    }

    private async void ChooseFolder_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { InitialDirectory = _activeDirectory ?? WorkingDirectory, AddToRecent = false };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true) await OpenInPathAsync(dialog.FolderName);
    }

    private void PathDragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetData(DataFormats.FileDrop) is string[] { Length: 1 } ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void PathDrop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        if (e.Data.GetData(DataFormats.FileDrop) is string[] { Length: 1 } paths) await OpenInPathAsync(paths[0]);
    }

    private void Post(object message) => TerminalView.CoreWebView2?.PostWebMessageAsJson(JsonSerializer.Serialize(message));

    private void Cancel_Click(object sender, RoutedEventArgs e) => Stop();
    public void Stop() => Stop("Terminal canceled.");

    private void Stop(string status)
    {
        ++_request;
        _opened = false;
        CloseShell();
        CancelButton.IsEnabled = false;
        TerminalStatus.Text = status;
    }

    private void CloseShell()
    {
        var old = _host;
        _host = null;
        if (old is not null) _closingShell = Task.Run(old.Dispose);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        _pageReady.TrySetCanceled();
        Stop();
        await _closingShell;
        TerminalView.Dispose();
    }
}


