using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using CodexControlCenter.Core;

namespace CodexControlCenter.App;

internal static class InspectorUi
{
    internal static Brush Background => (Brush)Application.Current.FindResource("Canvas");
    internal static Brush Surface => (Brush)Application.Current.FindResource("Raised");
    internal static Brush Text => (Brush)Application.Current.FindResource("Ink");
    internal static Brush Muted => (Brush)Application.Current.FindResource("Muted");
    internal static TextBlock Label(string text, double size = 13, bool muted = false) => new()
    {
        Text = text, FontSize = size, Foreground = muted ? Muted : Text,
        TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 0, 5)
    };
    internal static void Apply(Control control)
    {
        control.Background = Surface;
        control.Foreground = Text;
        control.FontFamily = new FontFamily("Segoe UI");
        control.FontSize = 13;
    }
}

public sealed class AgentInspectorPane : UserControl
{
    private readonly ListBox agents = new();
    private readonly StackPanel details = new();
    private readonly TextBlock status = InspectorUi.Label("", 12, true);
    private readonly HashSet<string> hidden = new(StringComparer.Ordinal);
    private ObservableCollection<ActivityEvent>? source;
    private bool updating;
    private bool refreshPending;

    private sealed record Row(string Key, string Name, ActivityEvent[] Events)
    {
        public override string ToString() => Name;
    }

    public AgentInspectorPane()
    {
        Background = InspectorUi.Background;
        Foreground = InspectorUi.Text;
        var root = new DockPanel { Margin = new Thickness(10) };
        Content = root;
        var header = new StackPanel();
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);
        var section = InspectorUi.Label("OBSERVED AGENTS", 11, true);
        section.FontFamily = new FontFamily("Consolas");
        header.Children.Add(section);
        header.Children.Add(InspectorUi.Label("Agent inspector", 15));
        header.Children.Add(status);
        var hide = new Button { Content = "Hide selected", HorizontalAlignment = HorizontalAlignment.Left, Padding = new Thickness(8, 3, 8, 3) };
        InspectorUi.Apply(hide);
        hide.Click += (_, _) =>
        {
            if (agents.SelectedItem is not Row row) return;
            hidden.Add(row.Key);
            Refresh();
        };
        var actions = new WrapPanel();
        actions.Children.Add(hide);
        var restore = new Button { Content = "Show hidden", HorizontalAlignment = HorizontalAlignment.Left, Padding = new Thickness(8, 3, 8, 3) };
        InspectorUi.Apply(restore);
        restore.Click += (_, _) => { hidden.Clear(); Refresh(); };
        restore.Margin = new Thickness(4, 0, 0, 0);
        actions.Children.Add(restore);
        header.Children.Add(actions);
        InspectorUi.Apply(agents);
        agents.MaxHeight = 220;
        agents.Margin = new Thickness(0, 8, 0, 8);
        DockPanel.SetDock(agents, Dock.Top);
        root.Children.Add(agents);
        var detailFrame = new Border { BorderThickness = new Thickness(1), Padding = new Thickness(9), Child =
            new ScrollViewer { Content = details, VerticalScrollBarVisibility = ScrollBarVisibility.Auto } };
        detailFrame.SetResourceReference(Border.BorderBrushProperty, "Line");
        detailFrame.SetResourceReference(Border.BackgroundProperty, "Recessed");
        root.Children.Add(detailFrame);
        agents.SelectionChanged += (_, _) => { if (!updating) ShowDetails(); };
    }

    public void Bind(ObservableCollection<ActivityEvent> events)
    {
        if (ReferenceEquals(source, events)) return;
        if (source != null) CollectionChangedEventManager.RemoveHandler(source, Changed);
        source = events;
        hidden.Clear();
        CollectionChangedEventManager.AddHandler(source, Changed);
        Refresh();
    }

    public void SelectObservedAgent(string name)
    {
        var row = agents.Items.OfType<Row>().FirstOrDefault(x => x.Name == name);
        if (row is not null)
        {
            agents.SelectedItem = row;
            agents.ScrollIntoView(row);
        }
    }

    private void Changed(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (refreshPending) return;
        refreshPending = true;
        Dispatcher.BeginInvoke(new Action(() => { refreshPending = false; Refresh(); }));
    }

    private static string Key(ActivityEvent e) => string.IsNullOrWhiteSpace(e.Detail) || e.Detail == "Subagent"
        ? e.SessionId + ":event:" + e.Id
        : e.SessionId + ":agent:" + e.Detail.Trim();

    private void Refresh()
    {
        var selected = (agents.SelectedItem as Row)?.Key;
        var rows = (source ?? new ObservableCollection<ActivityEvent>())
            .Where(e => e.Kind == "SubAgentActivity").OrderByDescending(e => e.Timestamp)
            .Take(1000).GroupBy(Key).Select(g => new Row(g.Key,
                string.IsNullOrWhiteSpace(g.First().Detail) ? "Subagent (unidentified)" : g.First().Detail.Trim(),
                g.ToArray())).ToArray();
        hidden.IntersectWith(rows.Select(r => r.Key));
        updating = true;
        agents.ItemsSource = rows.Where(r => !hidden.Contains(r.Key)).ToArray();
        agents.SelectedItem = agents.Items.Cast<Row>().FirstOrDefault(r => r.Key == selected);
        if (agents.SelectedItem == null && agents.Items.Count > 0) agents.SelectedIndex = 0;
        updating = false;
        status.FontFamily = new FontFamily("Consolas");
        status.Text = $"{agents.Items.Count} OBSERVED · RECENT EVENTS";
        ShowDetails();
    }

    private void ShowDetails()
    {
        details.Children.Clear();
        if (agents.SelectedItem is not Row row)
        {
            details.Children.Add(InspectorUi.Label("No visible agent observations.", 13, true));
            return;
        }
        var latest = row.Events[0];
        var identification = InspectorUi.Label("SELECTED OBSERVATION", 11, true);
        identification.FontFamily = new FontFamily("Consolas");
        details.Children.Add(identification);
        details.Children.Add(InspectorUi.Label(row.Name, 15));
        details.Children.Add(InspectorUi.Label("Last observed · " + latest.Title));
        var observedAt = InspectorUi.Label(latest.Timestamp.ToLocalTime().ToString("yyyy-MM-dd  HH:mm:ss"), 12, true);
        observedAt.FontFamily = new FontFamily("Consolas");
        details.Children.Add(observedAt);
        details.Children.Add(InspectorUi.Label("Model, parent, permissions and context usage unavailable unless supplied by the session.", 12, true));
        var divider = new Border { Height = 1, Margin = new Thickness(0, 6, 0, 7) };
        divider.SetResourceReference(Border.BackgroundProperty, "Line");
        details.Children.Add(divider);
        var activityHeader = InspectorUi.Label("RECENT ACTIVITY", 11, true);
        activityHeader.FontFamily = new FontFamily("Consolas");
        details.Children.Add(activityHeader);
        foreach (var e in row.Events.Take(50))
        {
            var line = InspectorUi.Label($"{e.Timestamp.ToLocalTime():HH:mm:ss}  {e.Title}", 12, true);
            line.FontFamily = new FontFamily("Consolas");
            details.Children.Add(line);
        }
    }
}
