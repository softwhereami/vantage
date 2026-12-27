using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using CodexControlCenter.Core;

namespace CodexControlCenter.App;

internal sealed record ProjectPreset(string? Model, string? Effort, string Layout, string Build, string Test,
    MainWindow.ProjectWorkspace? Workspace = null)
{
    public static string FileFor(string directory) => Path.Combine(CodexPaths.AppData,"ProjectPresets",
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.TrimEndingDirectorySeparator(
            Path.GetFullPath(directory)).ToUpperInvariant()))) + ".dat");

    public static ProjectPreset? Read(string directory)
    {
        var file = FileFor(directory);
        if (!File.Exists(file)) return null;
        if (new FileInfo(file).Length > 180000) throw new InvalidDataException();
        var plain = ProtectedData.Unprotect(File.ReadAllBytes(file),null,DataProtectionScope.CurrentUser);
        try { return JsonSerializer.Deserialize<ProjectPreset>(plain) ?? throw new InvalidDataException(); }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    public void Save(string directory)
    {
        var file = FileFor(directory);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var data = JsonSerializer.SerializeToUtf8Bytes(this);
        try
        {
            File.WriteAllBytes(file + ".tmp",ProtectedData.Protect(data,null,DataProtectionScope.CurrentUser));
            File.Move(file + ".tmp",file,true);
        }
        finally { CryptographicOperations.ZeroMemory(data); }
    }
}

public partial class MainWindow
{
    internal sealed record ProjectWorkspace(LayoutState Docks, PaneLayout Chats);

    private ProjectWorkspace CaptureProjectWorkspace(string directory)
    {
        var slots = new string?[4];
        for (int i = 0; i < _paneCount; i++)
            if (_slots[i] is { } id && _viewModel.IsProjectChat(id,directory)) slots[i] = id;
        return new(CaptureLayout(),new(_paneCount,slots,"",_paneWidth,_paneHeight,_targetSlot));
    }

    private bool ApplyProjectWorkspace(string directory, ProjectWorkspace workspace)
    {
        if (_viewModel.ProjectDirectory != directory || _viewModel.SelectedSession is not { IsSubagent:false } chat ||
            !_viewModel.IsProjectChat(chat.Id,directory) || workspace.Docks is not { OpenTabs:not null, Docks:not null, Pinned:not null } ||
            workspace.Chats is not { Count: >= 1 and <= 4, Slots.Length:4 } panes ||
            panes.Target < 0 || panes.Target >= panes.Count || !double.IsFinite(panes.Width) || !double.IsFinite(panes.Height))
            return false;
        var slots = new string?[4];
        for (int i = 0; i < panes.Count; i++)
            if (panes.Slots[i] is { } id && !slots.Contains(id) && _viewModel.IsProjectChat(id,directory)) slots[i] = id;
        var active = Array.IndexOf(slots,chat.Id);
        if (active < 0)
        {
            active = Array.IndexOf(slots,null,0,panes.Count);
            if (active < 0) active = panes.Target;
            slots[active] = chat.Id;
        }
        _slots = slots;
        _targetSlot = active;
        _paneWidth = Math.Clamp(panes.Width,.2,.8);
        _paneHeight = Math.Clamp(panes.Height,.2,.8);
        SetPaneCount(panes.Count);
        ApplyLayout(workspace.Docks);
        return true;
    }

    private void ProjectPreset_Click(object sender, RoutedEventArgs e) => ShowProjectPreset();
    private void ShowProjectPreset()
    {
        if (_viewModel.SelectedSession is not { IsSubagent:false } chat || _viewModel.ProjectDirectory is not { } directory)
        { _viewModel.ReportStatus("Open a project chat first."); return; }
        ProjectPreset? old;
        try { old = ProjectPreset.Read(directory); }
        catch { _viewModel.ReportStatus("Project preset unreadable. Original left intact."); return; }
        var model = old?.Model;
        var effort = old?.Effort;
        var modelLabel = new TextBlock { TextWrapping = TextWrapping.Wrap };
        void Label() => modelLabel.Text = model is null ? "New chats · use account preference" :
            $"New chats · {(model == "" ? "Runtime default" : model)}  {effort}";
        Label();
        var use = new Button { Content = "Use current model" };
        use.Click += (_,_) => { if (_viewModel.SelectedSession?.Id == chat.Id && _viewModel.PromptModel is { } current)
            { model = current.Id; effort = _viewModel.PromptEffort; Label(); } };
        var clear = new Button { Content = "Clear model" };
        clear.Click += (_,_) => { model = effort = null; Label(); };
        var layout = new ComboBox { ItemsSource = new[] { "development","conversation","code","agents","vault" },
            SelectedItem = old?.Layout ?? "development" };
        var apply = new Button { Content = "Apply layout" };
        apply.Click += (_,_) => { if (_viewModel.ProjectDirectory == directory && layout.SelectedItem is string key) ApplyPreset(key); };
        TextBox Field(string? text) => new() { Text = text ?? "", AcceptsReturn = true, MaxLength = 4000, Height = 64,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto };
        var build = Field(old?.Build);
        var test = Field(old?.Test);
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var workspace = old?.Workspace;
        var remember = new Button { Content = "Capture project layout", ToolTip = "Save the visible project chats, sizes and docked tools when you click Save." };
        var restore = new Button { Content = "Restore project layout", IsEnabled = workspace != null,
            ToolTip = "Keep the active chat as the composer recipient. Other projects and unavailable chats are skipped." };
        remember.Click += (_,_) =>
        {
            if (_viewModel.ProjectDirectory != directory || _viewModel.SelectedSession?.Id != chat.Id) return;
            workspace = CaptureProjectWorkspace(directory);
            restore.IsEnabled = true;
            status.Text = $"Captured {workspace.Chats.Count} panes. Click Save to keep this layout.";
        };
        restore.Click += (_,_) =>
        {
            if (workspace != null && _viewModel.SelectedSession?.Id == chat.Id)
                status.Text = ApplyProjectWorkspace(directory,workspace) ? "Layout restored. Recipient unchanged." : "This layout is unavailable.";
        };
        var stop = new Button { Content = "Stop task", IsEnabled = false };
        CancellationTokenSource? running = null;
        stop.Click += (_,_) => running?.Cancel();
        var form = new StackPanel { Children = {
            new TextBlock { Text = $"{CodexPaths.ProfileName} · {directory}", TextWrapping = TextWrapping.Wrap },
            modelLabel, new WrapPanel { Children = { use,clear,layout,apply } },
            new WrapPanel { Children = { remember,restore,stop } },
            new TextBlock { Text = "Enter a local .exe path on the first line and one argument per following line. Runs locally after review. Closing this dialog stops the task. No secrets.", TextWrapping = TextWrapping.Wrap },
            status } };
        void ActionField(string name,TextBox field)
        {
            var run = new Button { Content = $"Review and run {name}", HorizontalAlignment = HorizontalAlignment.Left };
            System.Windows.Automation.AutomationProperties.SetName(field,name);
            form.Children.Add(run); form.Children.Add(field);
            run.Click += async (_,_) =>
            {
                var lines = field.Text.ReplaceLineEndings("\n").TrimEnd().Split('\n');
                var exe = lines[0].Trim();
                if (!Path.IsPathFullyQualified(exe) || !exe.EndsWith(".exe",StringComparison.OrdinalIgnoreCase) || !IsSafeLocalFile(exe))
                { status.Text = "Select a regular local executable with an absolute path."; return; }
                if (_localTestRunning || _viewModel.SelectedSession?.Id != chat.Id || _viewModel.ProjectDirectory != directory) return;
                var args = lines.Skip(1).ToArray();
                if (!Confirm($"Run {name} with your Windows account outside the Codex sandbox? Project code may execute.\n{directory}\n{exe}\n{JsonSerializer.Serialize(args)}")) return;
                if (_viewModel.SelectedSession?.Id != chat.Id || _viewModel.ProjectDirectory != directory || !IsSafeLocalFile(exe)) return;
                using var task = new CancellationTokenSource();
                running = task;
                stop.IsEnabled = true;
                try
                {
                    run.IsEnabled = false; _localTestRunning = true;
                    status.Text = $"Running {name}…";
                    var started = DateTimeOffset.UtcNow;
                    var clock = System.Diagnostics.Stopwatch.StartNew();
                    var result = await GitService.RunProcessAsync(exe,directory,args,TimeSpan.FromMinutes(10),task.Token);
                    status.Text = $"{name} · exit {result.ExitCode} · {clock.Elapsed.TotalSeconds:N1}s";
                    var command = ProjectTaskEvidence.Command(exe,args);
                    _viewModel.RecordLocal(name == "test" ? "Test" : "Build",status.Text,
                        ProjectTaskEvidence.Detail(command,result.ExitCode,result.Output,result.Error),chat.Id,
                        new RecordedTestRun(command,directory,started),result.ExitCode);
                }
                catch (OperationCanceledException) when (task.IsCancellationRequested)
                {
                    status.Text = $"{name} · cancelled";
                    _viewModel.RecordLocal(name == "test" ? "Test" : "Build",status.Text,"Stopped by user.",chat.Id);
                }
                catch (Exception error) { status.Text = Operations.Safe(error.Message,300); }
                finally { running = null; stop.IsEnabled = false; _localTestRunning = false; run.IsEnabled = true; }
            };
        }
        ActionField("build",build); ActionField("test",test);
        var dialog = LocalDialog("Project preset", "Save",new StackPanel { Children = {
            new ScrollViewer { Content = form, MaxHeight = Math.Max(200,Math.Min(500,ActualHeight-165)),
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto } } });
        dialog.Closing += (_,_) => running?.Cancel();
        if (dialog.ShowDialog() != true || _viewModel.ProjectDirectory != directory ||
            _viewModel.SelectedSession?.Id != chat.Id) return;
        try { new ProjectPreset(model,effort,layout.SelectedItem as string ?? "development",build.Text,test.Text,workspace).Save(directory); }
        catch { _viewModel.ReportStatus("Unable to save this project preset."); }
    }
}
