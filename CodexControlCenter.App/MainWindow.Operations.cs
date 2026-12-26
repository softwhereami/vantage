using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation;
using System.Windows.Threading;
using CodexControlCenter.Core;

namespace CodexControlCenter.App;

public partial class MainWindow
{
    private void Operations_Click(object sender, RoutedEventArgs e) => OpenOperations("Timeline");

    private ComboBox? _operationsMode;
    private void OpenOperations(string initial)
    {
        ShowTool(OperationsTab);
        if (_operationsMode is not null) _operationsMode.SelectedItem = initial;
    }

    private FrameworkElement CreateOperations()
    {
        var page = new DockPanel { Margin = new Thickness(8) };
        var bar = new WrapPanel();
        var mode = new ComboBox { ItemsSource = new[] { "Timeline", "Execution", "Tools", "Context", "Attention", "Review" },
            SelectedItem = "Timeline", MinWidth = 118 };
        _operationsMode = mode;
        var query = new TextBox { Width = 145, Margin = new Thickness(5,0,5,0), ToolTip = "Filter by event, turn, thread or evidence" };
        AutomationProperties.SetName(query, "Search operations");
        AutomationProperties.SetName(mode, "View operations");
        var pause = new CheckBox { Content = "Pause", VerticalAlignment = VerticalAlignment.Center };
        var summary = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0,8,0,8) };
        summary.SetResourceReference(TextBlock.ForegroundProperty, "Accent");
        var items = new ListBox { DisplayMemberPath = "", HorizontalContentAlignment = HorizontalAlignment.Stretch };
        items.SetResourceReference(FontFamilyProperty,"TechFont");
        AutomationProperties.SetName(items,"Recorded operations");
        var detail = new TextBox { IsReadOnly = true, TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MaxHeight = 155, MinHeight = 65, Margin = new Thickness(0,8,0,0) };
        var actions = new WrapPanel();
        void Key(Panel parent, string label, Action run)
        {
            var b = new Button { Content = label, Margin = new Thickness(0,0,5,0) };
            b.Click += (_,_) => run();
            parent.Children.Add(b);
        }
        Key(bar, "Chat", () => ShowTool(ConversationTab));
        bar.Children.Add(mode); bar.Children.Add(query); bar.Children.Add(pause);
        foreach (var top in new FrameworkElement[] { bar,summary }) { DockPanel.SetDock(top,Dock.Top); page.Children.Add(top); }
        foreach (var bottom in new FrameworkElement[] { detail,actions }) { DockPanel.SetDock(bottom,Dock.Bottom); page.Children.Add(bottom); }
        var tree = new TreeView { Visibility = Visibility.Collapsed };
        AutomationProperties.SetName(tree,"Execution map by thread and turn");
        var surfaces = new Grid { Children = { items,tree } };
        page.Children.Add(surfaces);
        tree.SelectedItemChanged += (_,_) =>
        {
            if (tree.SelectedItem is not TreeViewItem node) return;
            items.SelectedItem = node.Tag;
            if (node.Tag is null) detail.Text = node.ToolTip?.ToString() ?? "";
        };
        MainViewModel.AgentActivityRow[] agents = [];
        var collapsed = new HashSet<(string Thread,string? Turn)>();
        void Map(IEnumerable<object> entries)
        {
            var prior = (tree.SelectedItem as TreeViewItem)?.Tag;
            tree.Items.Clear();
            var roots = new Dictionary<string,TreeViewItem>();
            TreeViewItem Root(string id)
            {
                if (roots.TryGetValue(id,out var node)) return node;
                node = new TreeViewItem { Header = "THREAD  /  " + id, ToolTip = $"Recorded thread {id}", IsExpanded = true };
                roots.Add(id,node); tree.Items.Add(node);
                return node;
            }
            void Add(TreeViewItem parent,object row)
            {
                var node = new TreeViewItem { Header = row.ToString(), ToolTip = row.ToString(), Tag = row };
                parent.Items.Add(node);
                if (row.Equals(prior)) node.IsSelected = true;
            }
            var included = entries.OfType<MainViewModel.AgentActivityRow>().Select(x => x.Session.Id).ToHashSet();
            var lookup = agents.ToDictionary(a => a.Session.Id);
            // Retain ancestors when filtering, so a match never appears under a guessed parent.
            foreach (var op in entries.OfType<Operation>())
                if (lookup.ContainsKey(op.Thread)) included.Add(op.Thread);
            foreach (var id in included.ToArray())
            {
                var current = id;
                while (lookup.TryGetValue(current,out var match) && match.Session.ParentThreadId is { } parent &&
                    lookup.ContainsKey(parent) && included.Add(parent)) current = parent;
            }
            var nodes = new Dictionary<string,TreeViewItem>();
            foreach (var agent in agents.Where(a => included.Contains(a.Session.Id)))
            {
                if (agent.Session.ParentThreadId is not { } parent) continue;
                if (!nodes.TryGetValue(parent,out var parentNode))
                {
                    if (!_viewModel.IsThreadInSelectedChat(parent)) continue;
                    parentNode = Root(parent);
                }
                var node = new TreeViewItem { Header = agent.ToString(), ToolTip = $"{parent} → {agent.Session.Id}",
                    Tag = agent, IsExpanded = true };
                nodes[agent.Session.Id] = node;
                parentNode.Items.Add(node);
                if (prior is MainViewModel.AgentActivityRow previous && previous.Session.Id == agent.Session.Id) node.IsSelected = true;
            }
            int expanded = 0;
            foreach (var branch in Operations.Execution(entries.OfType<Operation>()))
            {
                var key = (branch.Thread,branch.Turn);
                var label = $"{branch.Record}  /  {branch.Turn ?? "unlinked events"}";
                var group = new TreeViewItem { Header = label, ToolTip = $"{label}\n{branch.Events.Count} recorded events" };
                if (nodes.TryGetValue(branch.Thread,out var agentNode)) agentNode.Items.Add(group);
                else if (_viewModel.IsThreadInSelectedChat(branch.Thread)) Root(branch.Thread).Items.Add(group);
                else continue;
                group.IsExpanded = !collapsed.Contains(key) && (expanded++ < 3 || branch.Events.Any(x => x.Equals(prior)));
                group.Collapsed += (_,e) => { if (e.OriginalSource == group) collapsed.Add(key); };
                group.Expanded += (_,e) => { if (e.OriginalSource == group) collapsed.Remove(key); };
                foreach (var op in branch.Events) Add(group,op);
            }
        }
        Key(actions, "Source", () =>
        {
            if (items.SelectedItem is MainViewModel.AgentActivityRow row && _viewModel.ChildAgents.Any(a => a.Id == row.Session.Id))
                OpenChildAgent_Click(new Button { Tag = row.Session },new RoutedEventArgs());
            if (items.SelectedItem is not Operation op) return;
            if (_viewModel.ChildAgents.FirstOrDefault(a => a.Id == op.Thread) is { } child)
            {
                OpenChildAgent_Click(new Button { Tag = child },new RoutedEventArgs());
                return;
            }
            if (!_viewModel.IsThreadInSelectedChat(op.Thread)) return;
            if (_viewModel.ActivityFeed.FirstOrDefault(x => x.Id == op.Id && x.SessionId == op.Thread) is not { } source)
            { _viewModel.ReportStatus("Event no longer loaded."); return; }
            _viewModel.SelectedEvent = source;
            ShowTool(DetailTab);
        });
        Key(actions, "Dismiss", () =>
        {
            if (items.SelectedItem is Operation op && _viewModel.AttentionEvents.FirstOrDefault(e => e.Id == op.Id) is { } e)
                _viewModel.DismissAttention(e);
        });
        Key(actions, "Studio", ShowProfiles);
        Key(actions, "Changes", () => ShowTool(GitTab));
        Key(actions, "Outputs", () => Outputs_Click(this,new RoutedEventArgs()));
        var owner = _viewModel.SelectedSession?.Id;
        IReadOnlyList<Operation> rows = [];
        IReadOnlyList<Operation> agentRows = [];
        HashSet<string> alerts = [];
        string budget = "";
        void Filter()
        {
            var search = query.Text.Trim();
            bool Match(string value) => value.Contains(search,StringComparison.OrdinalIgnoreCase);
            var view = mode.SelectedItem as string;
            var visible = view is "Execution" or "Tools" ? rows.Concat(agentRows).OrderByDescending(r => r.At).Take(500) : rows;
            var filtered = visible.Where(r => view switch
            {
                "Execution" => r.Group is "Agent" or "Tool" or "Turn" or "Decision",
                "Tools" => r.Group == "Tool",
                "Context" => r.Group is "Observed" or "Submitted" or "Compaction" or "Vault",
                "Attention" => alerts.Contains(r.Id),
                "Review" => r.Group is "FileChange" or "Build" or "Test" or "Git" or "Checkpoint" or "Review" || r.NeedsAttention,
                _ => true
            }).Where(r => Match(r.Label) || Match(r.Evidence) || Match(r.Thread) || Match(r.Turn ?? "")).ToArray();
            var prior = items.SelectedItem;
            var entries = new List<object>();
            if (view == "Execution") entries.AddRange(agents.Where(x => Match(x.ToString()) || Match(x.Session.Id)));
            entries.AddRange(filtered);
            items.ItemsSource = entries;
            items.SelectedItem = entries.FirstOrDefault(x => x.Equals(prior)) ?? (view == "Execution" ? null : entries.FirstOrDefault());
            tree.Visibility = view == "Execution" ? Visibility.Visible : Visibility.Collapsed;
            items.Visibility = view == "Execution" ? Visibility.Collapsed : Visibility.Visible;
            if (view == "Execution") Map(entries);
            else tree.Items.Clear();
            summary.Text = $"{CodexPaths.ProfileName}  /  {_viewModel.SelectedSession?.Name}  ·  {entries.Count} shown  ·  latest 500 operations\n" +
                (view == "Context" ? $"{budget}  ·  per-file tokens unknown\n{Operations.ContextSummary(rows)} · reads do not confirm inclusion." :
                 view == "Execution" ? $"{agents.Length} observed agents  ·  {budget}  ·  select a child for its recorded work" :
                 $"{alerts.Count} alerts  ·  {budget}");
        }
        CancellationTokenSource? reading = null;
        items.SelectionChanged += async (_,_) =>
        {
            reading?.Cancel(); reading?.Dispose(); reading = null;
            detail.Text = items.SelectedItem switch
            {
                MainViewModel.AgentActivityRow child => $"{child.Session.ParentThreadId} → {child.Session.Id}\n{child.Session.AgentRole} · {child.Status}\nLast recorded {child.Session.LastActivityAt.LocalDateTime:g} · individual usage unknown",
                Operation op => $"{op.At.LocalDateTime:G}  /  {op.Source}  /  {op.Thread}  →  {op.Turn ?? "turn unknown"}  →  {op.Id}\n{op.Label}\n{op.Evidence}",
                _ => "No matching recorded events."
            };
            if (items.SelectedItem is not MainViewModel.AgentActivityRow selected || !page.IsVisible) return;
            reading = new();
            var token = reading.Token;
            var chat = _viewModel.SelectedSession?.Id;
            try
            {
                var text = await ReadAgentEvidenceAsync(selected.Session.Id,token);
                if (!token.IsCancellationRequested && _viewModel.SelectedSession?.Id == chat && page.IsVisible &&
                    ReferenceEquals(items.SelectedItem, selected)) detail.Text = text;
            }
            catch (OperationCanceledException) { }
            catch (Exception) { if (!token.IsCancellationRequested) detail.Text += "\nAgent history unavailable."; }
        };
        void Refresh()
        {
            if (owner != _viewModel.SelectedSession?.Id) { owner = _viewModel.SelectedSession?.Id; collapsed.Clear(); pause.IsChecked = false; query.Clear(); }
            if (pause.IsChecked == true) return;
            rows = _viewModel.CurrentOperations();
            agents = _viewModel.ChildAgentActivity.ToArray();
            agentRows = _viewModel.AgentOperations();
            alerts = _viewModel.AttentionEvents.Select(e => e.Id).ToHashSet();
            budget = Operations.Budget(_viewModel.RecordedUsage is { } usage && _viewModel.IsThreadInSelectedChat(usage.SessionId) ? usage : null);
            Filter();
        }
        bool queued = false;
        void Changed(object? sender, EventArgs e)
        {
            if (queued || !page.IsVisible) return;
            queued = true;
            Dispatcher.InvokeAsync(() => { queued = false; if (page.IsVisible) Refresh(); }, DispatcherPriority.Background);
        }
        void PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(MainViewModel.SelectedSession) && owner != _viewModel.SelectedSession?.Id) Refresh();
            else if (e.PropertyName == nameof(MainViewModel.RecordedUsage)) Changed(sender,e);
        }
        void AgentEvent(ActivityEvent e)
        {
            if (page.IsVisible && pause.IsChecked != true && _viewModel.ChildAgents.Any(a => a.Id == e.SessionId))
                Changed(null,EventArgs.Empty);
        }
        page.Loaded += (_,_) =>
        {
            _viewModel.ObservationReceived += AgentEvent;
            _viewModel.ActivityFeed.CollectionChanged += Changed;
            _viewModel.AttentionEvents.CollectionChanged += Changed;
            _viewModel.ChildAgentActivity.CollectionChanged += Changed;
            _viewModel.PropertyChanged += PropertyChanged;
            Refresh();
        };
        page.Unloaded += (_,_) =>
        {
            reading?.Cancel();
            _viewModel.ObservationReceived -= AgentEvent;
            _viewModel.ActivityFeed.CollectionChanged -= Changed;
            _viewModel.AttentionEvents.CollectionChanged -= Changed;
            _viewModel.ChildAgentActivity.CollectionChanged -= Changed;
            _viewModel.PropertyChanged -= PropertyChanged;
        };
        pause.Unchecked += (_,_) => Refresh();
        mode.SelectionChanged += (_,_) => Filter();
        query.TextChanged += (_,_) => Filter();
        page.IsVisibleChanged += (_,_) => { if (page.IsVisible) Refresh(); };
        return page;
    }
}
