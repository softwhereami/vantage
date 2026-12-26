using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using CodexControlCenter.Core;

namespace CodexControlCenter.App;

public partial class MonitorWidget : Window
{
    private bool traceQueued;
    public event Action<SessionInfo>? AgentRequested;

    public MonitorWidget(MainViewModel model)
    {
        InitializeComponent();
        DataContext = model;
        MonitorUsage.Content = new UsagePane(model);
        model.ActivityFeed.CollectionChanged += ActivityChanged;
        Closed += (_, _) => model.ActivityFeed.CollectionChanged -= ActivityChanged;
        void ActivityChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
        {
            if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset || MonitorEvents.SelectedIndex < 0)
                MonitorEvents.SelectedIndex = MonitorEvents.Items.Count == 0 ? -1 : 0;
            if (traceQueued) return;
            traceQueued = true;
            Dispatcher.InvokeAsync(() =>
            {
                traceQueued = false;
                if (IsLoaded) DrawActivityTrace(model.ActivityFeed);
            }, DispatcherPriority.Background);
        }
        Loaded += (_, _) =>
        {
            if (MonitorEvents.SelectedIndex < 0 && MonitorEvents.Items.Count > 0) MonitorEvents.SelectedIndex = 0;
        };
        DrawActivityTrace(model.ActivityFeed);
    }

    private void DrawActivityTrace(IReadOnlyCollection<ActivityEvent> events)
    {
        TraceBins.Children.Clear();
        TracePanel.Visibility = events.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (events.Count == 0) return;

        const int binCount = 12;
        const int minutesPerBin = 5;
        var step = TimeSpan.FromMinutes(minutesPerBin).Ticks;
        var latest = events.Max(item => item.Timestamp.UtcTicks);
        var end = new DateTimeOffset((latest / step + 1) * step, TimeSpan.Zero);
        var start = end.AddMinutes(-binCount * minutesPerBin);
        var counts = new int[binCount];
        foreach (var item in events)
            if (item.Timestamp >= start && item.Timestamp < end)
                counts[(item.Timestamp.UtcTicks - start.UtcTicks) / step]++;

        var peak = counts.Max();
        TraceRange.Text = $"{start.ToLocalTime():HH:mm}–{end.ToLocalTime():HH:mm}";
        var label = $"{counts.Sum()} shown events in one hour ending {end.ToLocalTime():g}. Five minutes per column.";
        TracePanel.ToolTip = label;
        AutomationProperties.SetName(TracePanel, label);
        for (var index = 0; index < binCount; index++)
        {
            var count = counts[index];
            var slot = start.AddMinutes(index * minutesPerBin).ToLocalTime();
            var column = new Border
            {
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(1, 0, 1, 0),
                Height = count == 0 ? 1 : 28d * count / peak,
                ToolTip = $"{slot:HH:mm}–{slot.AddMinutes(minutesPerBin):HH:mm} · {count} events"
            };
            column.SetResourceReference(Border.BackgroundProperty, count == 0 ? "Line" : "Accent");
            TraceBins.Children.Add(column);
        }
    }

    private void OpenWorkspace_Click(object sender, RoutedEventArgs e)
    {
        if (System.Windows.Application.Current is App app) app.RestoreWindow();
    }

    private void Agent_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: SessionInfo agent }) AgentRequested?.Invoke(agent);
    }
}
