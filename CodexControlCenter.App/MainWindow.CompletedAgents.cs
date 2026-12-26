using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using CodexControlCenter.Core;

namespace CodexControlCenter.App;

public partial class MainWindow
{
    private ActivityEvent[] _completedAgents = [];
    private Popup? _completedAgentsPopup;

    private void RefreshCompletedAgents()
    {
        var completed = _viewModel.AttentionEvents.Where(item => item.Kind == "SubAgentActivity" &&
            _viewModel.IsThreadInSelectedChat(item.SessionId)).ToArray();
        CompletedAgentsButton.Content = completed.Length == 1 ? "1 subagent completed  ▴" :
            $"{completed.Length} subagents completed  ▴";
        CompletedAgentsButton.Visibility = completed.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (_completedAgents.SequenceEqual(completed)) return;
        _completedAgents = completed;
        if (_completedAgentsPopup?.IsOpen == true) FillCompletedAgentsPopup();
    }

    private void CompletedAgents_Click(object sender, RoutedEventArgs e)
    {
        _completedAgentsPopup ??= new Popup
        {
            PlacementTarget = CompletedAgentsButton,
            Placement = PlacementMode.Top,
            VerticalOffset = -4,
            StaysOpen = false,
            AllowsTransparency = true
        };
        FillCompletedAgentsPopup();
        _completedAgentsPopup.IsOpen = _completedAgents.Length > 0;
    }

    private void FillCompletedAgentsPopup()
    {
        if (_completedAgentsPopup is not { } popup) return;
        if (_completedAgents.Length == 0) { popup.IsOpen = false; return; }
        var body = new DockPanel();
        var dismissAll = new Button { Content = "Dismiss all", HorizontalAlignment = HorizontalAlignment.Right,
            Style = (Style)FindResource("QuietButton") };
        dismissAll.Click += (_, _) => _viewModel.DismissAttention(_completedAgents);
        DockPanel.SetDock(dismissAll, Dock.Top);
        body.Children.Add(dismissAll);
        var rows = new StackPanel();
        foreach (var item in _completedAgents)
        {
            var row = new DockPanel();
            var agent = _viewModel.ChildAgents.FirstOrDefault(child => child.Id == item.Detail || child.AgentPath == item.Detail);
            var label = agent?.Name ?? (Guid.TryParse(item.Detail, out _) ? "Subagent" : item.Detail);
            var dismiss = new Button { Content = "Dismiss", Style = (Style)FindResource("QuietButton") };
            dismiss.Click += (_, _) => _viewModel.DismissAttention(item);
            DockPanel.SetDock(dismiss, Dock.Right);
            row.Children.Add(dismiss);
            row.Children.Add(new TextBlock { Text = label, TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 4, 0) });
            rows.Children.Add(row);
        }
        body.Children.Add(new ScrollViewer { Content = rows, MaxHeight = 240, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        popup.Child = new ConsoleFrame { Background = (System.Windows.Media.Brush)FindResource("Raised"),
            Padding = new Thickness(8), Width = 300, Child = body };
    }

    private void ComposerTools_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button anchor) return;
        var capabilities = CreateWorkbenchMenu();
        capabilities.PlacementTarget = anchor;
        capabilities.Placement = PlacementMode.Top;
        var access = _viewModel.MonitorOnly ? "Monitor only" : _viewModel.AccessMode;
        capabilities.Items.Add(new MenuItem { Header = $"Access · {access}", IsEnabled = false });
        var rules = _viewModel.RulesForSession(_viewModel.SelectedSession?.Id)
            .Where(rule => rule.Resource.Enabled && rule.Policy != ResourcePolicy.Off).ToArray();
        foreach (var rule in rules.Take(8))
            capabilities.Items.Add(new MenuItem { Header = $"{rule.Resource.Name} · {rule.Policy switch
            {
                ResourcePolicy.Always => "Always",
                ResourcePolicy.Once => "Once",
                _ => "When needed"
            }}", IsEnabled = false });
        if (rules.Length == 0)
            capabilities.Items.Add(new MenuItem { Header = "No skills or plugins selected here", IsEnabled = false });
        var manage = new MenuItem { Header = "Manage resources" };
        manage.Click += (_, _) => ShowTool(ResourcesInspectorTab);
        capabilities.Items.Add(manage);
        capabilities.IsOpen = true;
    }
}
