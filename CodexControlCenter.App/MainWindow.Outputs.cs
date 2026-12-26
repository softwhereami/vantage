using System.IO;
using System.Windows;
using System.Windows.Controls;
using CodexControlCenter.Core;

namespace CodexControlCenter.App;

public partial class MainWindow
{
    private void Outputs_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel.SelectedSession is not { } session)
        {
            _viewModel.ReportStatus("Open a chat to view its outputs.");
            return;
        }

        var items = ReportedArtifacts.Extract(_viewModel.ConversationEvents.Concat(_viewModel.TimelineEvents)
            .Where(item => _viewModel.IsThreadInSelectedChat(item.SessionId)).DistinctBy(item => item.Id));
        var rows = new StackPanel();
        if (items.Count == 0)
            rows.Children.Add(new TextBlock { Text = "No reported outputs in the loaded conversation.", TextWrapping = TextWrapping.Wrap });
        foreach (var item in items.Take(80))
        {
            var local = ResolvePreviewFile(item.Path);
            var state = "Outside the project or unavailable";
            if (local is null && _viewModel.ProjectDirectory is { } project && IsLocalAttachmentPath(project) &&
                TryProjectFile(item.Path, session.WorkingDirectory, out var candidate, allowMissing: true) &&
                !File.Exists(candidate)) state = "Missing";
            if (local is not null)
            {
                try
                {
                    var file = new FileInfo(local);
                    state = !file.Exists ? "Missing"
                        : file.LastWriteTimeUtc > item.Source.Timestamp.UtcDateTime.AddSeconds(2)
                            ? "Potentially stale · changed since report" : "Available";
                }
                catch (IOException) { state = "Unavailable"; }
                catch (UnauthorizedAccessException) { state = "Unavailable"; }
            }

            var panel = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
            panel.Children.Add(new TextBlock { Text = item.Path, TextWrapping = TextWrapping.Wrap, FontWeight = FontWeights.SemiBold });
            panel.Children.Add(new TextBlock { Text = $"{state} · {item.Source.Timestamp.LocalDateTime:g} · Turn {item.Source.TurnId ?? "unavailable"} · Codex {session.CodexVersion}", TextWrapping = TextWrapping.Wrap });
            var actions = new StackPanel { Orientation = Orientation.Horizontal };
            if (local is not null && (IsImageFile(local) || IsEditorFile(local)))
            {
                var open = new Button { Content = "Preview", Margin = new Thickness(0, 4, 4, 0) };
                open.Click += async (_, _) => await OpenConversationAttachmentAsync(item.Path, 1, false);
                actions.Children.Add(open);
            }
            var reveal = new Button { Content = "Show in Explorer", Margin = new Thickness(0, 4, 0, 0) };
            reveal.Click += async (_, _) => await OpenConversationAttachmentAsync(item.Path, 1, true);
            actions.Children.Add(reveal);
            panel.Children.Add(actions);
            rows.Children.Add(panel);
        }
        if (items.Count > 80)
            rows.Children.Add(new TextBlock { Text = "Showing the 80 newest reported outputs." });
        LocalDialog("Outputs", "Close", new StackPanel
        {
            Children = { new ScrollViewer { Content = rows, MaxHeight = 480, VerticalScrollBarVisibility = ScrollBarVisibility.Auto } }
        }).ShowDialog();
    }
}
