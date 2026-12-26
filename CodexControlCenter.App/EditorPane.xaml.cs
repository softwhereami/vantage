using System.Collections.ObjectModel;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using CodexControlCenter.Core;
using Microsoft.Win32;
using Microsoft.Web.WebView2.Core;
using System.Windows.Threading;

namespace CodexControlCenter.App;

public static class AppAccentPalette
{
    public sealed record Palette(string Name, string Accent, string Focus, string Selected, string EditorSelection);
    public static IReadOnlyList<Palette> Choices { get; } = [
        new("Console", "#7CC5CC", "#24424B", "#1A333B", "#23404A"),
        new("Ocean", "#A9CBFF", "#344762", "#28384D", "#354D6D"),
        new("Violet", "#D1BAFF", "#493B60", "#392F4B", "#51406D"),
        new("Sage", "#A9D8BC", "#344B3D", "#293A30", "#395645")
    ];
    public static Palette Current { get; private set; } = Choices[0];

    public static void Apply(string? name)
    {
        ApplyDisplay(Choices.FirstOrDefault(choice => choice.Name == name) ?? Choices[0]);
    }

    public static void ApplyDisplay(Palette palette)
    {
        Current = palette;
        if (Application.Current is not { } app) return;
        SetBrush("Accent", Current.Accent);
        SetBrush("FocusFill", Current.Focus);
        SetBrush("Selected", Current.Selected);
        void SetBrush(string key, string hex)
        {
            var color = (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(hex);
            if (app.TryFindResource(key) is System.Windows.Media.SolidColorBrush { IsFrozen: false } brush) brush.Color = color;
            else app.Resources[key] = new System.Windows.Media.SolidColorBrush(color);
        }
    }
}

public partial class EditorPane : UserControl
{
    public void RefreshAccent()
    {
        if (_ready) Post(new { type = "accent", accent = AppAccentPalette.Current.Accent,
            selection = AppAccentPalette.Current.EditorSelection,
            background = FindResource("Canvas").ToString(), foreground = FindResource("Ink").ToString() });
    }

    private readonly EditorFileService _files = new();
    private readonly EditorRecoveryStore _recovery = new(Path.Combine(CodexPaths.AppData, "EditorRecovery"),
        bytes => ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser),
        bytes => ProtectedData.Unprotect(bytes, null, DataProtectionScope.CurrentUser));
    private bool _recoveryLoaded;
    private bool _recoveryWarning;
    private bool _recoveryNotice;
    private readonly ObservableCollection<EditorDocument> _documents = [];
    private readonly HashSet<string> _saving = [];
    private bool _ready;
    private bool _initializing;
    private bool _checking;
    private int _watchIndex;
    private readonly DispatcherTimer _watchTimer = new() { Interval = TimeSpan.FromSeconds(3) };
    public bool HasUnsavedChanges => _documents.Any(document => document.IsDirty);
    public CheckBox FollowToggle => FollowToggleControl;

    public bool IsPathOpen(string path)
    {
        var prefix = Path.TrimEndingDirectorySeparator(path) + Path.DirectorySeparatorChar;
        return _documents.Any(document => string.Equals(document.Path, path, StringComparison.OrdinalIgnoreCase)
            || document.Path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
    }
    public event Action<string, string>? SelectionAttached;
    public event Action<string, string>? FileActivity;
    public event Action<string, int>? LocationChanged;
    private readonly Dictionary<string, int> _openLines = [];
    public void DiscardRecoveryForOpenDocuments()
    {
        foreach (var document in _documents) DeleteRecovery(document.Path);
    }

    public EditorPane()
    {
        InitializeComponent();
        TabList.ItemsSource = _documents;
        Loaded += async (_, _) => await InitializeEditorAsync();
        Loaded += (_, _) => _watchTimer.Start();
        Unloaded += (_, _) => _watchTimer.Stop();
        _watchTimer.Tick += async (_, _) => await CheckExternalAsync();
    }

    private async Task CheckExternalAsync()
    {
        if (_checking) return;
        _checking = true;
        try
        {
            var snapshot = _documents.ToArray();
            if (snapshot.Length == 0) return;
            var count = Math.Min(4, snapshot.Length);
            for (var i = 0; i < count; i++)
            {
                var document = snapshot[_watchIndex % snapshot.Length];
                _watchIndex = (_watchIndex + 1) % snapshot.Length;
                if (_saving.Contains(document.Id)) continue;
                var baseline = document.File;
                bool changed;
                try
                {
                    var info = new FileInfo(baseline.Path);
                    var stamp = (info.Length, info.LastWriteTimeUtc);
                    if (stamp == document.CheckedStamp) continue;
                    var disk = await _files.OpenAsync(baseline.Path);
                    changed = disk.DiskHash != baseline.DiskHash;
                    if (document.File != baseline || !_documents.Contains(document)) continue;
                    document.CheckedStamp = stamp;
                    if (changed && !document.IsDirty && document.PendingReload is null && _ready)
                    {
                        document.PendingReload = disk;
                        Post(new { type = "replace", id = document.Id, text = disk.Text });
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    changed = true;
                    document.CheckedStamp = null;
                }
                if (document.File != baseline || !_documents.Contains(document)) continue;
                if (changed && !document.DiskChanged && TabList.SelectedItem == document)
                    EditorStatus.Text = "File changed or became unavailable on disk. Reload or save a copy.";
                document.DiskChanged = changed;
            }
        }
        finally { _checking = false; }
    }

    private async Task InitializeEditorAsync()
    {
        if (_ready || _initializing || EditorView.CoreWebView2 is not null) return;
        _initializing = true;
        try
        {
            var assets = Path.Combine(AppContext.BaseDirectory, "EditorWeb");
            if (!File.Exists(Path.Combine(assets, "index.html")))
            {
                EditorStatus.Text = "Editor assets are missing. Run npm install and npm run build in EditorAssets.";
                return;
            }
            var environment = await CoreWebView2Environment.CreateAsync(
                userDataFolder: Path.Combine(CodexPaths.AppData, "WebView2"));
            await EditorView.EnsureCoreWebView2Async(environment);
            HardwarePanel.TrackWebView(EditorView);
            var web = EditorView.CoreWebView2
                ?? throw new InvalidOperationException("WebView2 initialization did not create a browser instance.");
            web.Settings.AreDevToolsEnabled = false;
            web.Settings.IsStatusBarEnabled = false;
            web.NewWindowRequested += (_, e) => e.Handled = true;
            web.PermissionRequested += (_, e) => e.State = CoreWebView2PermissionState.Deny;
            web.DownloadStarting += (_, e) => e.Cancel = true;
            web.NavigationStarting += (_, e) =>
            {
                if (!e.Uri.StartsWith("https://codex-editor.local/", StringComparison.OrdinalIgnoreCase))
                    e.Cancel = true;
            };
            web.WebMessageReceived += OnWebMessage;
            web.SetVirtualHostNameToFolderMapping("codex-editor.local", assets,
                CoreWebView2HostResourceAccessKind.DenyCors);
            web.Navigate("https://codex-editor.local/index.html");
            EditorStatus.Text = "Initializing Monaco editor…";
        }
        catch (Exception ex) { EditorStatus.Text = $"Editor unavailable: {ex.Message}"; }
        finally { _initializing = false; }
    }

    private async void OnWebMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (!e.Source.StartsWith("https://codex-editor.local/", StringComparison.OrdinalIgnoreCase)) return;
        try
        {
            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            var message = doc.RootElement;
            if (!message.TryGetProperty("type", out var type)) return;
            var kind = type.GetString();
            if (kind == "ready")
            {
                _ready = true;
                RefreshAccent();
                if (!_recoveryLoaded) { _recoveryLoaded = true; RestoreRecovery(); }
                foreach (var opened in _documents) PostOpen(opened);
                EditorStatus.Text = "Editor ready · changes stay local until you save";
                return;
            }
            if (!message.TryGetProperty("id", out var idValue)
                || idValue.GetString() is not { } id) return;
            var openedDocument = _documents.FirstOrDefault(d => d.Id == id);
            if (openedDocument is null) return;
            if (kind == "cursor" && TabList.SelectedItem == openedDocument
                && message.TryGetProperty("line", out var cursor) && cursor.TryGetInt32(out var line) && line > 0)
                LocationChanged?.Invoke(openedDocument.Path, line);
            if (kind == "dirty" && message.TryGetProperty("dirty", out var dirty))
            {
                openedDocument.IsDirty = dirty.GetBoolean();
                if (!openedDocument.IsDirty) DeleteRecovery(openedDocument.Path);
            }
            if (kind == "replace-result" && openedDocument.PendingReload is { } refreshed)
            {
                if (message.GetProperty("applied").GetBoolean())
                {
                    openedDocument.File = refreshed;
                    openedDocument.DiskChanged = false;
                    if (TabList.SelectedItem == openedDocument) EditorStatus.Text = $"Reloaded {openedDocument.Name} from disk.";
                }
                openedDocument.PendingReload = null;
            }
            if (kind == "recovery" && message.TryGetProperty("text", out var recoveryText) && openedDocument.IsDirty)
            {
                try
                {
                    _recovery.Save(openedDocument.File, recoveryText.GetString() ?? "");
                    if (!_recoveryNotice)
                    {
                        _recoveryNotice = true;
                        EditorStatus.Text = "Unsaved recovery snapshots are encrypted for your Windows account.";
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
                {
                    if (!_recoveryWarning)
                    {
                        _recoveryWarning = true;
                        MessageBox.Show("An editor recovery snapshot could not be saved. Keep this tab open and save your work.",
                            "Recovery unavailable", MessageBoxButton.OK, MessageBoxImage.Warning);
                    }
                }
            }
            if (kind == "save" && message.TryGetProperty("text", out var text)
                && message.TryGetProperty("version", out var version))
                await SaveAsync(openedDocument, text.GetString() ?? "", version.GetInt32());
            if (kind == "copy" && message.TryGetProperty("text", out var copyText))
                await SaveCopyAsync(openedDocument, copyText.GetString() ?? "");
            if (kind == "selection" && TabList.SelectedItem == openedDocument)
            {
                var content = message.GetProperty("text").GetString() ?? "";
                if (message.TryGetProperty("tooLarge", out var large) && large.GetBoolean())
                    EditorStatus.Text = "Select a smaller excerpt before attaching.";
                else if (string.IsNullOrWhiteSpace(content)) EditorStatus.Text = "Select text first.";
                else SelectionAttached?.Invoke($"{openedDocument.Name}:{message.GetProperty("line").GetInt32()}", content);
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            EditorStatus.Text = "Ignored an invalid editor message.";
        }
    }

    private void RestoreRecovery()
    {
        try
        {
            foreach (var record in _recovery.Load())
            {
                if (!WorkbenchDialogChrome.Confirm(Window.GetWindow(this), "Editor recovery",
                    $"Restore the unsaved buffer for {record.Path} in the editor?", "Restore")) continue;
                if (_documents.Any(d => string.Equals(d.Path, record.Path, StringComparison.OrdinalIgnoreCase))) continue;
                var file = new EditorFile(record.Path, record.Text, record.DiskHash, record.Utf8Bom, record.LineEnding);
                var document = new EditorDocument(file) { Recovered = true, IsDirty = true };
                _documents.Add(document);
                TabList.SelectedItem = document;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            EditorStatus.Text = "Recovery storage is unavailable.";
        }
    }

    private void DeleteRecovery(string path)
    {
        try { _recovery.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            EditorStatus.Text = "A recovery snapshot could not be removed.";
        }
    }

    public async Task OpenFileAsync(string path, int line = 0, Func<bool>? stillCurrent = null)
    {
        try
        {
            if (stillCurrent?.Invoke() == false) return;
            path = Path.GetFullPath(path);
            var existing = _documents.FirstOrDefault(d =>
                string.Equals(d.Path, path, StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
            {
                TabList.SelectedItem = existing;
                if (line > 0)
                {
                    if (_ready) Post(new { type = "jump", id = existing.Id, line });
                    else _openLines[existing.Id] = line;
                }
                return;
            }
            var file = await _files.OpenAsync(path);
            if (stillCurrent?.Invoke() == false) return;
            if (_documents.Any(open => open.Path.Equals(path, StringComparison.OrdinalIgnoreCase)))
            {
                await OpenFileAsync(path, line, stillCurrent);
                return;
            }
            var document = new EditorDocument(file);
            _documents.Add(document);
            if (line > 0) _openLines[document.Id] = line;
            TabList.SelectedItem = document;
            if (_ready) PostOpen(document);
            EditorStatus.Text = $"Opened {path}";
            FileActivity?.Invoke("Editor", $"Opened {document.Name}");
        }
        catch (Exception ex)
        {
            if (stillCurrent?.Invoke() != false) EditorStatus.Text = $"Open failed: {ex.Message}";
        }
    }

    private async Task SaveAsync(EditorDocument document, string text, int version)
    {
        if (!_saving.Add(document.Id)) { Post(new { type = "save-failed", id = document.Id, version }); return; }
        try
        {
            var result = await _files.SaveAsync(document.File, text);
            if (result.Outcome == SaveOutcome.Saved)
            {
                document.File = document.File with { DiskHash = result.DiskHash!, Text = text };
                document.Recovered = false;
                document.DiskChanged = false;
                Post(new { type = "saved", id = document.Id, version });
                EditorStatus.Text = $"Saved {document.Path}";
                FileActivity?.Invoke("Editor", $"Saved {document.Name}");
            }
            else
            {
                Post(new { type = "save-failed", id = document.Id, version });
                EditorStatus.Text = result.Outcome switch
                {
                    SaveOutcome.Conflict => "Save blocked: the file changed on disk. Your editor buffer is preserved.",
                    SaveOutcome.Missing => "Save blocked: the file was removed. Your editor buffer is preserved.",
                    _ => "Save blocked for this file type. Your editor buffer is preserved."
                };
                MessageBox.Show(EditorStatus.Text, "Vantage", MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                FileActivity?.Invoke("Conflict", $"Save blocked for {document.Name}");
            }
        }
        catch (Exception ex)
        {
            Post(new { type = "save-failed", id = document.Id, version });
            EditorStatus.Text = $"Save failed: {ex.Message}. Your editor buffer is preserved.";
            FileActivity?.Invoke("Error", $"Save failed for {document.Name}");
        }
        finally { _saving.Remove(document.Id); }
    }

    private void PostOpen(EditorDocument document) => Post(new
    {
        type = "open", id = document.Id,
        uri = new Uri(document.Path).AbsoluteUri,
        text = document.File.Text,
        recovered = document.Recovered,
        language = EditorLanguage(document.Path),
        line = _openLines.Remove(document.Id, out var line) ? line : 0
    });

    private void AttachSelection_Click(object sender, RoutedEventArgs e)
    {
        if (_ready && TabList.SelectedItem is EditorDocument document)
            Post(new { type = "request-selection", id = document.Id });
    }

    private void Post(object message)
    {
        if (EditorView.CoreWebView2 is not null)
            EditorView.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(message));
    }

    private static string EditorLanguage(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".cs" => "csharp", ".java" => "java", ".js" or ".jsx" => "javascript",
        ".ts" or ".tsx" => "typescript", ".json" => "json", ".css" => "css",
        ".html" or ".htm" => "html", ".py" => "python", ".rs" => "rust",
        ".go" => "go", ".c" or ".h" => "c", ".cpp" or ".hpp" => "cpp",
        ".md" => "markdown", ".xml" => "xml", ".yml" or ".yaml" => "yaml",
        ".toml" => "ini", _ => "plaintext"
    };

    private async void TabList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        EditorView.Visibility = TabList.SelectedItem is EditorDocument ? Visibility.Visible : Visibility.Hidden;
        EditorEmpty.Visibility = EditorView.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        if (TabList.SelectedItem is not EditorDocument document || !_ready) return;
        Post(new { type = "activate", id = document.Id });
        if (document.DiskChanged)
            EditorStatus.Text = "File changed on disk. Reload or save a copy.";
        await CheckExternalAsync();
    }

    private void SaveCopy_Click(object sender, RoutedEventArgs e)
    {
        if (TabList.SelectedItem is EditorDocument document && _ready)
            Post(new { type = "copy-request", id = document.Id });
    }

    private async Task SaveCopyAsync(EditorDocument document, string text)
    {
        var dialog = new SaveFileDialog { FileName = document.Name, Title = "Save editor copy", OverwritePrompt = false };
        if (dialog.ShowDialog() != true) return;
        try
        {
            await _files.SaveCopyAsync(document.File, text, dialog.FileName);
            EditorStatus.Text = $"Saved copy to {dialog.FileName}";
        }
        catch (Exception ex) { EditorStatus.Text = $"Copy failed: {ex.Message}. Choose a new file name."; }
    }

    private async void Reload_Click(object sender, RoutedEventArgs e)
    {
        if (TabList.SelectedItem is not EditorDocument document || !_ready) return;
        if (!WorkbenchDialogChrome.Confirm(Window.GetWindow(this), "Reload file",
            $"Reload {document.Name} from disk and discard the unsaved edits?", "Reload")) return;
        try
        {
            var refreshed = await _files.OpenAsync(document.Path);
            document.File = refreshed;
            document.Recovered = false;
            document.DiskChanged = false;
            Post(new { type = "replace-force", id = document.Id, text = refreshed.Text });
            EditorStatus.Text = $"Reloaded {document.Name}";
        }
        catch (Exception ex) { EditorStatus.Text = $"Reload failed: {ex.Message}"; }
    }

    private async void Open_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { CheckFileExists = true, Multiselect = true, Title = "Open files" };
        if (dialog.ShowDialog() != true) return;
        foreach (var path in dialog.FileNames) await OpenFileAsync(path);
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (TabList.SelectedItem is EditorDocument document && _ready)
            Post(new { type = "save-request", id = document.Id });
    }

    private void SaveAll_Click(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        foreach (var document in _documents.Where(d => d.IsDirty))
            Post(new { type = "save-request", id = document.Id });
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        if (TabList.SelectedItem is not EditorDocument document) return;
        if (document.IsDirty && !WorkbenchDialogChrome.Confirm(Window.GetWindow(this), "Unsaved changes",
            $"Close {document.Name} and discard its unsaved editor buffer?", "Discard")) return;
        Post(new { type = "close", id = document.Id });
        DeleteRecovery(document.Path);
        _documents.Remove(document);
        TabList.SelectedItem = _documents.LastOrDefault();
    }

    private void FileDragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void FileDrop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] paths) return;
        foreach (var path in paths.Where(File.Exists)) await OpenFileAsync(path);
        e.Handled = true;
    }
}
