using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using CodexControlCenter.Core;

namespace CodexControlCenter.App;

public partial class AgentProfilesPane
{
    internal MainViewModel? SessionModel { get; init; }
    private readonly Dictionary<string, AgentMonitor> _monitors = new();
    private readonly Dictionary<string, Button> _nodes = new();
    private readonly DispatcherTimer _pulse = new() { Interval = TimeSpan.FromSeconds(2) };
    private CancellationTokenSource? _reading;
    private int _cursor;
    private readonly AgentMonitor _parentReport = new();

    internal void OpenDashboard(bool create)
    {
        if (create) { New_Click(this, new()); return; }
        ResetInspection();
        _observedAgent = null;
        Profiles.SelectedIndex = ObservedAgents.SelectedIndex = -1;
        _draft = null;
        Status.Text = "";
        HighlightAgent(null);
        UpdateLayoutState();
        ObservedEditor.ScrollToTop();
    }

    private void Overview_Click(object sender, RoutedEventArgs e) => OpenDashboard(false);

    private void Starter_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string key, Content: string name }) return;
        var instructions = key switch
        {
            "review" => "Review the proposed changes for regressions. Report findings with file paths and explain their impact. Do not edit files.",
            "test" => "Identify the relevant tests, run them and summarize failures, coverage gaps and remaining checks.",
            _ => "Investigate the question using available sources. Summarize the evidence, cite sources and call out uncertainties."
        };
        StartTemplate(new AgentProfile { Name = name, Role = name, Persona = instructions });
    }

    internal void ShowParentReport()
    {
        if (IsVisible)
            Capacity.Text = HardwareSampler.PhysicalMemory() is { } memory
                ? $"RAM  {(memory.Total - memory.Used) / 1073741824d:F1} GiB FREE" : "RAM  —";
        if (_observedAgent is not null || _draft is not null) return;
        var model = SessionModel;
        var chat = model?.SelectedSession;
        var plan = chat is null ? null : model!.ResumeFor(chat.Id).Agents;
        PlanSummary.Text = plan is not null
            ? $"Staged for next prompt · {string.Join(", ", plan.Profiles.Select(p => p.Name))}"
            : chat is null ? "Create a template now or choose a chat to view its activity."
            : "No assignment staged · Choose a role to prepare a task.";
        string thread = chat is null ? "" : model!.PhysicalRecipient(chat.Id);
        _parentReport.Update(AgentReport.From(thread, chat is null ? [] :
            model!.ActivityFeed.Where(item => item.SessionId == thread).Take(300), model?.RecordedUsage));
        ActivityPanel.DataContext = _parentReport;
    }

    private sealed class AgentMonitor : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;
        private AgentReport? report;
        public string Request { get; private set; } = "Waiting for records…";
        public string Response => report?.Response ?? "";
        public string Coverage { get; private set; } = "Reading local activity…";
        public IReadOnlyList<DateTimeOffset> OperationTimes => report?.OperationTimes ?? [];
        public IReadOnlyList<Operation> Recent => report?.Recent ?? [];
        private double? ContextUsage => report?.Usage is { LastContextTokens: long used, ContextWindowTokens: > 0 } usage
            ? Math.Clamp(100d * used / usage.ContextWindowTokens.Value, 0, 100) : null;
        public double ContextPercent => ContextUsage ?? 0;
        public string ContextLabel => ContextUsage is double value ? $"CONTEXT  {value:F0}%" : "CONTEXT  —";
        public string Progress => report is null ? "—" : $"{report.CompletedTurns} completed";
        public string Tools => report?.Tools.ToString("N0") ?? "—";
        public string Tokens => report?.Usage is not { } usage ? "Unreported" :
            usage.TotalReportedTokens?.ToString("N0") ?? $"{usage.InputTokens?.ToString("N0") ?? "—"} in · {usage.OutputTokens?.ToString("N0") ?? "—"} out";
        public string Elapsed
        {
            get
            {
                if (report?.Started is not { } start) return "Unreported";
                var span = (report.Finished ?? DateTimeOffset.UtcNow) - start;
                if (span < TimeSpan.Zero) return "Unreported";
                return $"{(int)span.TotalHours:00}:{span.Minutes:00}:{span.Seconds:00}" +
                    (report.Finished is null ? " since start" : "");
            }
        }

        public void Update(AgentReport? value)
        {
            report = value;
            Request = value is null ? "Activity unavailable" : string.IsNullOrWhiteSpace(value.Request)
                ? "No task recorded" : value.Request;
            Coverage = value is null ? "Could not read local history." :
                $"Last 300 records · checked {DateTime.Now:T}" + (value.Recent.Count == 0 ? " · No operations recorded" : "");
            PropertyChanged?.Invoke(this, new(null));
        }
    }

    private AgentMonitor MonitorFor(string id)
    {
        if (!_monitors.TryGetValue(id, out var monitor)) _monitors[id] = monitor = new();
        return monitor;
    }

    private void InitializeDashboard()
    {
        SizeChanged += (_, _) => UpdateLayoutState();
        _pulse.Tick += (_, _) => { ShowParentReport(); RefreshReports(); };
        IsVisibleChanged += (_, _) => SetMonitoring();
        Unloaded += (_, _) => StopMonitoring();
        Loaded += (_, _) => SetMonitoring();
    }

    private void SyncDashboard()
    {
        var ids = _observedRows.Select(r => r.Id).ToHashSet();
        foreach (var id in _monitors.Keys.Where(id => !ids.Contains(id)).ToArray()) _monitors.Remove(id);
        DrawHierarchy();
        SetMonitoring();
    }

    private void UpdateOverview()
    {
        int pending = _observedRows.Count(r => r.Pending);
        Overview.Text = $"{_observedRows.Length} {(_observedRows.Length == 1 ? "agent" : "agents")} · {_profiles.Count} {(_profiles.Count == 1 ? "template" : "templates")}" +
            (pending > 0 ? $" · {pending} pending" : "");
    }

    private void StopMonitoring()
    {
        _pulse.Stop();
        _reading?.Cancel();
    }

    private void SetMonitoring()
    {
        if (!IsLoaded || !IsVisible) { StopMonitoring(); return; }
        ShowParentReport();
        _pulse.Start();
        RefreshReports();
    }

    // Read the selected agent first, then a bounded round-robin batch.
    private async void RefreshReports()
    {
        if (_reading != null || !_pulse.IsEnabled || SessionModel is not { SelectedSession: { } owner } model) return;
        using var read = new CancellationTokenSource();
        _reading = read;
        try
        {
            var rows = _observedRows;
            var batch = new List<ObservedChoice>();
            if (_observedAgent is { } selected) batch.Add(selected);
            for (int i = 0; i < Math.Min(rows.Length, 3); i++)
            {
                _cursor %= rows.Length;
                batch.Add(rows[_cursor++]);
            }
            foreach (var row in batch.DistinctBy(r => r.Id))
            {
                if (read.IsCancellationRequested || model.SelectedSession?.Id != owner.Id) return;
                var child = model.ChildAgents.FirstOrDefault(a => a.Id == row.Id && a.ParentThreadId == row.ParentThreadId);
                if (child is null || !model.IsSelectedAgent(row.Id)) continue;
                try
                {
                    var (events, usage) = await model.InspectChildAsync(child, read.Token);
                    if (read.IsCancellationRequested || model.SelectedSession?.Id != owner.Id) return;
                    if (_monitors.GetValueOrDefault(row.Id) == row.Monitor && model.IsSelectedAgent(row.Id) &&
                        model.ChildAgents.Any(a => a.Id == child.Id && a.ParentThreadId == child.ParentThreadId && a.LogPath == child.LogPath))
                        row.Monitor.Update(AgentReport.From(child.Id, events, usage));
                }
                catch (OperationCanceledException) { return; }
                catch (Exception) { if (!read.IsCancellationRequested) row.Monitor.Update(null); }
            }
        }
        finally { _reading = null; }
    }

    private void DrawHierarchy()
    {
        Network.Children.Clear();
        _nodes.Clear();
        var ids = _observedRows.Select(r => r.Id).ToHashSet();
        var children = _observedRows.ToLookup(r => r.ParentThreadId is { } parent && ids.Contains(parent) ? parent : "");
        var queue = new Queue<(string Id, int Depth)>();
        queue.Enqueue(("", 0));
        var levels = new Dictionary<int, int>();
        var positions = new Dictionary<string, Point> { [""] = new(12, 12) };
        Network.Width = 150;
        Network.Height = 66;
        var root = new Button { Content = "Parent chat", ToolTip = "View parent activity", Width = 126, Height = 38 };
        root.Click += Overview_Click;
        Place(root, positions[""]);
        _nodes[""] = root;
        while (queue.TryDequeue(out var parent))
        {
            int depth = parent.Depth + 1;
            var source = positions[parent.Id];
            foreach (var child in children[parent.Id])
            {
                var point = new Point(12 + depth * 158, Math.Max(source.Y, levels.GetValueOrDefault(depth)));
                levels[depth] = (int)point.Y + 49;
                positions[child.Id] = point;
                var line = new System.Windows.Shapes.Polyline
                {
                    StrokeThickness = 1.5,
                    Points = new PointCollection { new(source.X + 126,source.Y + 19), new(point.X - 16,source.Y + 19),
                        new(point.X - 16,point.Y + 19), new(point.X,point.Y + 19) }
                };
                line.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty,"FrameLine");
                Network.Children.Add(line);
                var node = new Button { Width = 126, Height = 38, Tag = child.Id,
                    Content = new TextBlock { Text = child.DisplayName, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 104 },
                    ToolTip = $"{child.RoleLabel} · {child.Context}" };
                System.Windows.Automation.AutomationProperties.SetName(node, child.DisplayName);
                node.Click += (_, _) =>
                {
                    ObservedAgents.SelectedItem = _observedItems.FirstOrDefault(a => a.Id == child.Id);
                    if (ObservedAgents.SelectedItem is { } item) ObservedAgents.ScrollIntoView(item);
                };
                Place(node, point);
                _nodes[child.Id] = node;
                Network.Width = Math.Max(Network.Width, point.X + 138);
                Network.Height = Math.Max(Network.Height, point.Y + 50);
                queue.Enqueue((child.Id, depth));
            }
        }
        HighlightAgent(_observedAgent?.Id);

        void Place(Button button, Point point)
        {
            Canvas.SetLeft(button, point.X);
            Canvas.SetTop(button, point.Y);
            Network.Children.Add(button);
        }
    }

    private void HighlightAgent(string? id)
    {
        id ??= "";
        foreach (var pair in _nodes)
        {
            pair.Value.SetResourceReference(BackgroundProperty, pair.Key == id ? "Accent" : "Raised");
            pair.Value.SetResourceReference(ForegroundProperty, pair.Key == id ? "ActionInk" : "Ink");
        }
    }

    private void ClearChoices_Click(object sender, RoutedEventArgs e)
    {
        foreach (var choice in Profiles.Items.OfType<TemplateChoice>()) choice.IsChecked = false;
    }

    private void StartTemplate(AgentProfile profile)
    {
        ResetInspection();
        Profiles.SelectedIndex = ObservedAgents.SelectedIndex = -1;
        _observedAgent = null;
        ShowDraft(profile);
        Status.Text = "Unsaved template · Save to make it available for assignments.";
        NameField.Focus();
        NameField.SelectAll();
    }

    private void Copy_Click(object sender, RoutedEventArgs e) => SaveEditor(copy: true);

    private void SaveAndAssign_Click(object sender, RoutedEventArgs e)
    {
        if (SaveEditor() && SelectedProfile is { } saved && ProfilesRequested?.Invoke([saved]) == true)
            Status.Text = $"Staged {saved.Name} for the next prompt.";
    }

    private void CancelTemplate_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedProfile is { } saved) ShowDraft(saved);
        else
        {
            _draft = null;
            OpenDashboard(false);
        }
        Status.Text = "";
    }
}
