using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using CodexControlCenter.Core;

namespace CodexControlCenter.App;

public partial class MainWindow
{
    private bool _widgetsQueued;

    private void QueueSessionWidgets()
    {
        if (_widgetsQueued) return;
        _widgetsQueued = true;
        Dispatcher.InvokeAsync(() => { _widgetsQueued = false; RefreshSessionWidgets(); },
            System.Windows.Threading.DispatcherPriority.Background);
    }

    private async Task<bool> ApplySessionWidgetActionAsync(SessionActionWidget widget)
    {
        if (_viewModel.SelectedSession is not { } chat) return false;
        switch (widget.Kind)
        {
            case "checkpoint":
                Checkpoints_Click();
                return true;
            case "review-filter":
                ShowTool(GitTab);
                SourceControlRecordedTab.IsSelected = true;
                RecordedTurnFilter.SelectedIndex = widget.Target == "turn" ? 1 : 0;
                return true;
            case "test-reference":
            case "reproduction":
                var test = await FindWidgetEventAsync(chat.Id, widget.Target);
                if (_viewModel.SelectedSession?.Id != chat.Id) return false;
                if (test is null || !TestFreshness.IsTestResult(test)) return WidgetUnavailable("This widget has no matching recorded test in the current chat.");
                if (widget.Kind == "test-reference")
                {
                    ShowTestsSummary(test);
                    return true;
                }
                if (!WorkbenchDialogChrome.Confirm(this, widget.Title, widget.Text, "Review recorded test")) return false;
                _ = RunReviewedTestAsync(chat, test);
                return true;
            case "open-files":
            case "artifact-locations":
                return ShowWidgetFiles(widget, chat);
            case "checklist":
                var reference = await FindWidgetEventAsync(chat.Id, widget.Target);
                return _viewModel.SelectedSession?.Id == chat.Id && ShowWidgetChecklist(widget, chat, reference);
            case "measurement":
            case "check-files":
                _ = RunWidgetFileCheckAsync(widget, chat);
                return true;
            default:
                return false;
        }
    }

    private bool WidgetUnavailable(string reason) { _viewModel.ReportStatus(reason); return false; }

    private Task<ActivityEvent?> FindWidgetEventAsync(string chat, string id) => id.Length == 0
        ? Task.FromResult<ActivityEvent?>(null) : _viewModel.ReadChatEventAsync(chat, id);

    private bool TryWidgetPath(string input, out string path, out int line)
    {
        path = "";
        line = 1;
        var colon = input.LastIndexOf(':');
        if (colon > 0 && int.TryParse(input[(colon + 1)..], out var number) && number > 0)
        { line = number; input = input[..colon]; }
        if (_viewModel.ProjectDirectory is not { } root || input.Length == 0 || Path.IsPathRooted(input) || input.Contains(':')) return false;
        var pieces = input.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        if (pieces.Any(piece => piece is "." or ".." || piece.EndsWith(' ') || piece.EndsWith('.') ||
            piece.Equals(".git", StringComparison.OrdinalIgnoreCase) || piece.Equals(".codex", StringComparison.OrdinalIgnoreCase) ||
            piece.Equals(".ssh", StringComparison.OrdinalIgnoreCase) || piece.StartsWith(".env", StringComparison.OrdinalIgnoreCase) ||
            piece.EndsWith(".key", StringComparison.OrdinalIgnoreCase) || piece.EndsWith(".pem", StringComparison.OrdinalIgnoreCase))) return false;
        try
        {
            var candidate = Path.GetFullPath(input, root);
            var relative = Path.GetRelativePath(root, candidate);
            if (Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar)) return false;
            for (var current = candidate; current is not null; current = Path.GetDirectoryName(current))
            {
                if ((Directory.Exists(current) || File.Exists(current)) &&
                    (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return false;
            }
            path = candidate;
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { return false; }
    }

    private bool ShowWidgetFiles(SessionActionWidget widget, SessionInfo chat)
    {
        var items = new ListBox { ItemsSource = widget.Paths, MinHeight = 95, MaxHeight = 180, SelectionMode = SelectionMode.Extended };
        var attach = new Button { Content = "Attach selected lines", Margin = new Thickness(0, 6, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Left };
        var contents = new StackPanel { Children = { items } };
        if (widget.Kind == "open-files") contents.Children.Add(attach);
        var dialog = LocalDialog(widget.Title, "Open selected", contents);
        bool attachLines = false;
        attach.Click += (_, _) => { attachLines = true; dialog.DialogResult = true; };
        if (items.Items.Count > 0) items.SelectedIndex = 0;
        if (dialog.ShowDialog() != true || _viewModel.SelectedSession?.Id != chat.Id) return false;
        var chosen = items.SelectedItems.Cast<string>().ToArray();
        _ = PerformWidgetFileSelectionAsync(chat.Id, chosen, attachLines);
        return true;
    }

    private async Task PerformWidgetFileSelectionAsync(string chat, IReadOnlyList<string> chosen, bool attach)
    {
        var root = _viewModel.ProjectDirectory;
        foreach (var item in chosen)
        {
            if (_viewModel.SelectedSession?.Id != chat || _viewModel.ProjectDirectory != root) return;
            if (!TryWidgetPath(item, out var path, out var line)) { WidgetUnavailable("A widget path is outside the supported project folders."); continue; }
            try
            {
                if (attach && File.Exists(path))
                {
                    if (new FileInfo(path).Length > 2 * 1024 * 1024) { WidgetUnavailable("Select a smaller file to attach lines."); continue; }
                    var data = await new EditorFileService().OpenAsync(path);
                    if (_viewModel.SelectedSession?.Id != chat || _viewModel.ProjectDirectory != root) return;
                    var excerpt = string.Join("\n", data.Text.ReplaceLineEndings("\n").Split('\n')
                        .Skip(Math.Max(0, line - 1)).Take(5));
                    if (excerpt.Length > 0) AttachExcerpt(item, excerpt[..Math.Min(3000, excerpt.Length)], "Selected lines from session widget");
                }
                else if (Directory.Exists(path))
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true });
                else if (File.Exists(path)) await OpenLocalMediaAsync(path, line);
                else WidgetUnavailable($"Path is not available yet: {item}");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            { WidgetUnavailable(error.Message); }
        }
    }

    private bool ShowWidgetChecklist(SessionActionWidget widget, SessionInfo chat, ActivityEvent? reference)
    {
        var key = "checklist " + widget.Title;
        var saved = (_viewModel.WidgetState(chat.Id, key) ?? "").Split('\n');
        var tasks = widget.Choices.Select(item => new CheckBox { Content = new TextBlock { Text = item, TextWrapping = TextWrapping.Wrap },
            IsChecked = saved.Contains(item, StringComparer.Ordinal), Margin = new Thickness(0, 2, 0, 2) }).ToArray();
        var contents = new StackPanel();
        foreach (var task in tasks) contents.Children.Add(task);
        var test = reference is not null && TestFreshness.IsTestResult(reference) ? reference : null;
        var edit = reference is { Kind: "FileChange" } ? reference : null;
        Action? open = null;
        var dialog = LocalDialog(widget.Title, "Save checklist", contents);
        void Link(string label, Action action)
        {
            var button = new Button { Content = label, Style = (Style)FindResource("QuietButton"), HorizontalAlignment = HorizontalAlignment.Left };
            button.Click += (_, _) => { open = action; dialog.DialogResult = false; };
            contents.Children.Insert(contents.Children.Count - 1, button);
        }
        if (test is not null) Link(LaterProjectEdits(test).Length > 0 ? "Review test · may be stale" : "Review test result",
            () => ShowTestsSummary(test));
        if (edit is not null) Link("View recorded diff", () => ShowRecordedChanges(edit));
        if (widget.Paths.Count > 0) Link("Open related files", () => ShowWidgetFiles(widget with { Kind = "open-files" }, chat));
        if (dialog.ShowDialog() == true && _viewModel.SelectedSession?.Id == chat.Id)
            _viewModel.SetWidgetState(chat.Id, key, string.Join("\n", tasks.Select((task, index) => (task, index))
                .Where(entry => entry.task.IsChecked == true).Select(entry => widget.Choices[entry.index])));
        else open?.Invoke();
        return true;
    }

    private async Task RunWidgetFileCheckAsync(SessionActionWidget widget, SessionInfo chat)
    {
        var root = _viewModel.ProjectDirectory;
        var locations = widget.Paths.Select(label => (Label: label, Safe: TryWidgetPath(label, out var file, out _), File: file)).ToArray();
        var result = await Task.Run(() => locations.Select(location =>
        {
            if (!location.Safe) return (location.Label, Value: "outside supported project paths");
            try
            {
                var info = new FileInfo(location.File);
                if (!info.Exists) return (location.Label, Value: "missing");
                if (widget.Kind == "measurement") return (location.Label, Value: $"{info.Length:N0} bytes");
                if (info.Length > 4 * 1024 * 1024) return (location.Label, Value: "file too large to compare");
                using var stream = info.OpenRead();
                return (location.Label, Value: Convert.ToHexString(SHA256.HashData(stream)));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { return (location.Label, Value: "unavailable"); }
        }).ToArray());
        if (_viewModel.SelectedSession?.Id != chat.Id || _viewModel.ProjectDirectory != root) return;
        var report = new StringBuilder();
        var key = widget.Kind + " " + widget.Title;
        var prior = _viewModel.WidgetState(chat.Id, key) ?? "";
        var snapshot = string.Join("\n", result.Select(row => row.Label + "\t" + row.Value));
        var reference = widget.Kind == "measurement" ? await FindWidgetEventAsync(chat.Id, widget.Target) : null;
        if (_viewModel.SelectedSession?.Id != chat.Id || _viewModel.ProjectDirectory != root) return;
        if (reference is { TestRun: { } original } &&
            (RecentTestResults().FirstOrDefault(entry => entry.TestRun?.Command == original.Command
                && entry.TestRun?.WorkingDirectory == original.WorkingDirectory && entry.Timestamp >= reference.Timestamp) ?? reference)
                is { TestRun.StartedAt: { } started } test)
        {
            var measurement = $"Recorded duration · {(test.Timestamp - started).TotalSeconds:0.##} s";
            snapshot = string.Join("\n", new[] { snapshot, measurement }.Where(value => value.Length > 0));
            var previousDuration = prior.Split('\n').FirstOrDefault(row => row.StartsWith("Recorded duration · ", StringComparison.Ordinal));
            report.AppendLine(previousDuration is null ? measurement : $"{previousDuration} → {measurement}");
        }
        if (widget.Text.Length > 0) report.AppendLine(widget.Text);
        foreach (var item in result)
        {
            var previous = prior.Split('\n').FirstOrDefault(row => row.StartsWith(item.Label + "\t", StringComparison.Ordinal));
            var priorValue = previous?.Split('\t', 2)[1];
            var now = item.Value;
            var comparison = widget.Kind == "check-files" && now.Length == 64
                ? priorValue is null ? "baseline recorded" : priorValue == now ? "unchanged" : "changed"
                : priorValue is null ? now : $"{priorValue} → {now}";
            report.AppendLine($"{item.Label} · {comparison}");
        }
        if (result.Length == 0 && snapshot.Length == 0) report.AppendLine("No comparable local measurement was found.");
        if (snapshot.Length > 0) _viewModel.SetWidgetState(chat.Id, key, snapshot);
        LocalDialog(widget.Title, "Close", new StackPanel { Children = { new TextBlock { Text = report.ToString(), TextWrapping = TextWrapping.Wrap } } }).ShowDialog();
    }
}
