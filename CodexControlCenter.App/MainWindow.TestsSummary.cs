using Process = System.Diagnostics.Process;
using ProcessStartInfo = System.Diagnostics.ProcessStartInfo;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using CodexControlCenter.Core;

namespace CodexControlCenter.App;

public partial class MainWindow
{
    private bool _localTestRunning;

    private void ShowTestsSummary_Click(object sender, RoutedEventArgs e) => ShowTestsSummary();

    private static string DisplayTestCommand(ActivityEvent test) =>
        test.TestRun?.Command ?? test.Detail.Split('\n', 2)[0].TrimEnd('\r');

    private ActivityEvent[] RecentTestResults() => _viewModel.ActivityFeed
        .Where(test => _viewModel.IsThreadInSelectedChat(test.SessionId) && TestFreshness.IsTestResult(test))
        .GroupBy(test => (DisplayTestCommand(test).Trim(), Directory: test.TestRun?.WorkingDirectory ?? test.SessionId))
        .Select(group => group.MaxBy(test => test.Timestamp)!)
        .OrderByDescending(test => test.Timestamp).Take(80).ToArray();

    private string[] LaterProjectEdits(ActivityEvent test)
    {
        if (_viewModel.SelectedSession is not { } session || _viewModel.ProjectDirectory is not { } root) return [];
        return _viewModel.FileEvents.Where(edit => _viewModel.IsThreadInSelectedChat(edit.SessionId) &&
                TestFreshness.MayBeStale(test, edit))
            .SelectMany(RecordedFileChange.From)
            .Select(change => change.Path)
            .Where(path => ResolveRecordedEdit(root, session.WorkingDirectory, path))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static bool ResolveRecordedEdit(string root, string cwd, string path)
    {
        try
        {
            return Path.IsPathFullyQualified(cwd) && IsUnderProject(root, Path.GetFullPath(path, cwd));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException) { return false; }
    }

    private static bool IsUnderProject(string root, string path)
    {
        var relative = Path.GetRelativePath(root, path);
        return !Path.IsPathRooted(relative) && relative != ".." &&
            !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) &&
            !relative.Split(Path.DirectorySeparatorChar).Contains(".git", StringComparer.OrdinalIgnoreCase);
    }

    private void ShowTestsSummary() => ShowTestsSummary(null);

    private void ShowTestsSummary(ActivityEvent? focused)
    {
        if (_viewModel.SelectedSession is not { } session) return;
        var tests = RecentTestResults();
        if (focused is not null && tests.All(item => item.Id != focused.Id)) tests = [focused, .. tests];
        var list = new ListBox { ItemsSource = tests, DisplayMemberPath = nameof(ActivityEvent.Title), Height = 130 };
        var detail = new TextBox { IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
            Height = 130, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var rerun = new Button { Content = "Review local rerun…", IsEnabled = false, Margin = new Thickness(0, 5, 5, 0) };
        var copy = new Button { Content = "Copy displayed command", IsEnabled = false, Margin = new Thickness(0, 5, 0, 0) };
        var panel = new StackPanel { Children =
        {
            new TextBlock { Text = tests.Length == 0 ? "No completed test commands recorded in this chat." :
                "Latest recorded result per command and folder. Later known file edits may make a result stale.", TextWrapping = TextWrapping.Wrap },
            list, detail, new StackPanel { Orientation = Orientation.Horizontal, Children = { rerun, copy } }
        } };
        var dialog = LocalDialog("Test results", "Close", panel);
        dialog.Width = 580;
        list.SelectionChanged += (_, _) =>
        {
            if (list.SelectedItem is not ActivityEvent test) return;
            var later = LaterProjectEdits(test);
            var supported = !_localTestRunning && _viewModel.ProjectDirectory is { } root &&
                test.TestRun is { } run && TryReviewTestRun(run, root, out _, out _);
            detail.Text = $"{DisplayTestCommand(test)}\n{test.Timestamp.LocalDateTime:g} · " +
                (later.Length > 0 ? $"Tests may be stale. {later.Length} file(s) changed." :
                    "No later known file edits recorded.") +
                (later.Length > 0 ? "\n" + string.Join("\n", later.Take(4)) : "") +
                (test.TestRun is { } metadata ? $"\nRecorded folder: {metadata.WorkingDirectory}" : "") +
                (supported ? "" : "\nExact local rerun unavailable.");
            rerun.IsEnabled = supported;
            copy.IsEnabled = true;
        };
        copy.Click += (_, _) =>
        {
            if (list.SelectedItem is ActivityEvent test)
                try { Clipboard.SetText(DisplayTestCommand(test)); } catch (System.Runtime.InteropServices.ExternalException) { }
        };
        rerun.Click += async (_, _) =>
        {
            if (list.SelectedItem is not ActivityEvent test) return;
            dialog.DialogResult = false;
            await RunReviewedTestAsync(session, test);
        };
        if (focused is not null && tests.FirstOrDefault(item => item.Id == focused.Id) is { } selection)
            list.SelectedItem = selection;
        else if (tests.Length > 0) list.SelectedIndex = 0;
        dialog.ShowDialog();
    }

    private static bool TryReviewTestRun(RecordedTestRun run, string root, out string cwd, out string[] args)
    {
        cwd = "";
        args = [];
        if (!Path.IsPathFullyQualified(run.WorkingDirectory) || !TestFreshness.TryParseDotnetTest(run.Command, out args))
            return false;
        try
        {
            cwd = Path.GetFullPath(run.WorkingDirectory);
            if (!IsUnderProject(root, cwd) || !SafeDirectory(cwd)) return false;
            if (args.Length == 2) return SafeTarget(Path.GetFullPath(args[1], cwd));
            var candidates = Directory.EnumerateFiles(cwd).Where(path =>
            {
                var extension = Path.GetExtension(path);
                return extension.Equals(".sln", StringComparison.OrdinalIgnoreCase) ||
                    extension.Equals(".slnx", StringComparison.OrdinalIgnoreCase) ||
                    extension.EndsWith("proj", StringComparison.OrdinalIgnoreCase);
            }).ToArray();
            return candidates.Length > 0 && candidates.All(SafeTarget);

            bool SafeTarget(string target) => IsUnderProject(root, target) && File.Exists(target) &&
                SafeDirectory(Path.GetDirectoryName(target)!) &&
                (File.GetAttributes(target) & FileAttributes.ReparsePoint) == 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { return false; }

        static bool SafeDirectory(string path)
        {
            for (var directory = new DirectoryInfo(path); directory is not null; directory = directory.Parent)
                if (!directory.Exists || (directory.Attributes & FileAttributes.ReparsePoint) != 0) return false;
            return true;
        }
    }

    private async Task RunReviewedTestAsync(SessionInfo session, ActivityEvent test)
    {
        if (_localTestRunning || _viewModel.SelectedSession?.Id != session.Id ||
            !_viewModel.IsThreadInSelectedChat(test.SessionId) || _viewModel.ProjectDirectory is not { } root ||
            test.TestRun is not { } run) return;
        if (!TryReviewTestRun(run, root, out var cwd, out var args))
        {
            _viewModel.ReportStatus("The recorded test command or folder is unavailable.");
            return;
        }
        if (!Confirm($"Run this test locally? Test code and build tasks will execute.\n\n{run.Command}\n\nFolder\n{cwd}")) return;
        if (_localTestRunning || _viewModel.SelectedSession?.Id != session.Id ||
            !_viewModel.IsThreadInSelectedChat(test.SessionId) || _viewModel.ProjectDirectory != root ||
            !TryReviewTestRun(run, root, out cwd, out args))
        {
            _viewModel.ReportStatus("The reviewed command or folder is no longer available.");
            return;
        }
        try
        {
            var executable = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet", "dotnet.exe");
            if (!File.Exists(executable)) { _viewModel.ReportStatus("The system dotnet executable was not found."); return; }
            var start = new ProcessStartInfo(executable) { WorkingDirectory = cwd, UseShellExecute = false,
                RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
            foreach (var arg in args) start.ArgumentList.Add(arg);
            _localTestRunning = true;
            _viewModel.ReportStatus("Running reviewed local test…");
            var startedAt = DateTimeOffset.UtcNow;
            using var process = Process.Start(start) ?? throw new IOException("Could not start dotnet.");
            static async Task<string> ReadBounded(StreamReader reader)
            {
                var buffer = new char[4096];
                var text = new System.Text.StringBuilder();
                int count;
                while ((count = await reader.ReadAsync(buffer.AsMemory())) > 0)
                    if (text.Length < 12000) text.Append(buffer, 0, Math.Min(count, 12000 - text.Length));
                return text.ToString();
            }
            var stdout = ReadBounded(process.StandardOutput);
            var stderr = ReadBounded(process.StandardError);
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(10));
            try
            {
                await process.WaitForExitAsync(timeout.Token);
                await Task.WhenAll(stdout, stderr).WaitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                _viewModel.ReportStatus("Local test timed out.");
                return;
            }
            var output = await stdout + "\n" + await stderr;
            _viewModel.RecordLocal("Test", "Local test · " + run.Command,
                $"{run.Command}\nExit code: {process.ExitCode}\n\n{SessionExporter.Redact(output)}", session.Id, run with { StartedAt = startedAt }, process.ExitCode);
            _viewModel.ReportStatus($"Local test finished with exit code {process.ExitCode}.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or ArgumentException)
        { _viewModel.ReportStatus($"Could not run local test: {ex.Message}"); }
        finally { _localTestRunning = false; }
    }
}
