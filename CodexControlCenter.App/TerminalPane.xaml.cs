using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace CodexControlCenter.App;

/// <summary>Owns independent terminal sessions and their lifetime.</summary>
public partial class TerminalPane : UserControl, IAsyncDisposable
{
    private readonly List<TerminalSessionPane> _sessions = [];
    private readonly List<Task> _closing = [];
    private string _workingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    private int _fontSize = 14, _scrollback = 3000;
    private bool _blink = true;
    private string _cursor = "block", _background = "#080D10", _foreground = "#DCE8E7", _accent = "#7CC5CC";
    private int _nextNumber;
    private bool _disposed;

    public TerminalPane() => InitializeComponent();

    public string WorkingDirectory
    {
        get => _workingDirectory;
        set
        {
            _workingDirectory = value;
            foreach (var session in _sessions) session.WorkingDirectory = value;
        }
    }

    public void Configure(int fontSize, int scrollback, bool blink, string cursor, string background, string foreground, string accent)
    {
        _fontSize = Math.Clamp(fontSize, 8, 32);
        _scrollback = Math.Clamp(scrollback, 0, 100000);
        _blink = blink;
        _cursor = cursor is "block" or "bar" or "underline" ? cursor : "block";
        _background = ValidColor(background) ? background : "#080D10";
        _foreground = ValidColor(foreground) ? foreground : "#DCE8E7";
        _accent = ValidColor(accent) ? accent : "#7CC5CC";
        foreach (var session in _sessions)
            session.Configure(_fontSize, _scrollback, _blink, _cursor, _background, _foreground, _accent);
    }

    private static bool ValidColor(string? color) =>
        color is { Length: 7 } && color[0] == '#' && color.Skip(1).All(Uri.IsHexDigit);

    public int ShellCount => _sessions.Count;

    public bool HasRunningProcess => _sessions.Any(session => session.HasRunningProcess) || _closing.Any(task => !task.IsCompleted);

    public void SetWorkingDirectory(string directory) => WorkingDirectory = directory;

    public Task OpenAsync()
    {
        if (_disposed) return Task.CompletedTask;
        return Current is { } session ? session.OpenAsync() : NewShellAsync();
    }

    public Task OpenInPathAsync(string path)
    {
        if (_disposed) return Task.CompletedTask;
        if (Current is { } current) return current.OpenInPathAsync(path);
        return OpenFirstInPathAsync(path);
    }

    private async Task OpenFirstInPathAsync(string path)
    {
        var session = CreateSession();
        if (session is not null) await session.OpenInPathAsync(path);
    }

    public async Task NewShellAsync()
    {
        var session = CreateSession();
        if (session is not null) await session.OpenAsync();
    }

    private TerminalSessionPane? CreateSession()
    {
        if (_disposed) return null;
        var session = new TerminalSessionPane { WorkingDirectory = WorkingDirectory };
        session.Configure(_fontSize, _scrollback, _blink, _cursor, _background, _foreground, _accent);
        var number = ++_nextNumber;
        var label = new TextBlock
        {
            FontFamily = (FontFamily)FindResource("TechFont"),
            Text = $"{session.ShellLabel} {number:00}"
        };
        var tab = new TabItem { Header = label, Content = session };
        tab.ToolTip = $"Shell {number}";
        session.ShellLabelChanged += () => label.Text = $"{session.ShellLabel} {number:00}";
        _sessions.Add(session);
        ShellTabs.Items.Add(tab);
        ShellTabs.SelectedItem = tab;
        return session;
    }

    private TerminalSessionPane? Current => (ShellTabs.SelectedItem as TabItem)?.Content as TerminalSessionPane;

    private async void NewShell_Click(object sender, RoutedEventArgs e) => await NewShellAsync();

    private async void CloseShell_Click(object sender, RoutedEventArgs e)
    {
        if (ShellTabs.SelectedItem is not TabItem tab || tab.Content is not TerminalSessionPane session) return;
        _sessions.Remove(session);
        ShellTabs.Items.Remove(tab);
        tab.Content = null;
        var closing = session.DisposeAsync().AsTask();
        _closing.Add(closing);
        try { await closing; }
        finally { _closing.Remove(closing); }
    }

    public void Stop() => Current?.Stop();

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await Task.WhenAll(_closing.ToArray());
        foreach (var session in _sessions.ToArray()) await session.DisposeAsync();
        _sessions.Clear();
        ShellTabs.Items.Clear();
    }
}




