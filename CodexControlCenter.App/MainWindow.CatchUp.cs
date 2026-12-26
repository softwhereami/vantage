using System.Windows;
using System.Windows.Controls;
using CodexControlCenter.Core;

namespace CodexControlCenter.App;

public partial class MainWindow
{
    private async void CatchUp_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel.SelectedSession is not { } chat || sender is not Button anchor) return;
        var through = DateTimeOffset.UtcNow;
        anchor.IsEnabled = false;
        try
        {
            var snapshot = await _viewModel.ReadCatchUpAsync(chat.Id);
            var events = snapshot.Events;
            if (_viewModel.SelectedSession?.Id != chat.Id) return;
            var notices = _approvals.Where(item => IsSelectedApproval(item) && item.Connection.IsApprovalPending(item.Request)).ToArray();
            var content = new StackPanel();
            var rows = new StackPanel();
            Action? navigate = null;
            var dialog = LocalDialog("Since I last looked", "Mark reviewed", content);
            dialog.Width = 540;
            void Link(string text, Action action)
            {
                var link = new Button { Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap },
                    Style = (Style)FindResource("QuietButton"), HorizontalContentAlignment = HorizontalAlignment.Left };
                link.Click += (_, _) => { navigate = action; dialog.DialogResult = false; };
                rows.Children.Add(link);
            }
            void Header(string text) => rows.Children.Add(new TextBlock { Text = text, FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(4, 8, 4, 4) });
            var previous = _viewModel.ResumeFor(chat.Id).ReviewedThrough;
            content.Children.Insert(0, new TextBlock { Text = previous is { } stamp
                ? $"Reviewed through {stamp.LocalDateTime:g}" : "Recent local records · first review",
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(4, 3, 4, 8) });
            if (notices.Length > 0)
            {
                Header("Pending approvals");
                foreach (var approval in notices)
                    Link(approval.Title, () => { ShowTool(ConversationTab); ApprovalList.SelectedItem = approval; InlineApproval.BringIntoView(); });
            }
            var edits = events.Where(item => item.Kind == "FileChange").ToArray();
            if (edits.Length > 0)
            {
                Header("Recorded edits");
                foreach (var edit in edits) Link(edit.Title, () => ShowRecordedChanges(edit));
            }
            var tests = events.Where(TestFreshness.IsTestResult).ToArray();
            if (tests.Length > 0)
            {
                Header("Test results");
                foreach (var test in tests)
                {
                    var stale = LaterProjectEdits(test).Length > 0;
                    Link($"{test.Title}{(stale ? " · may be stale" : "")}", () => ShowTestsSummary(test));
                }
            }
            var recordedApprovals = events.Where(item => item.Kind == "Permission").ToArray();
            if (recordedApprovals.Length > 0)
            {
                Header("Recorded approval activity");
                foreach (var activity in recordedApprovals)
                    Link($"{activity.Timestamp.LocalDateTime:g} · {activity.Title}", () => InspectCatchUpEvent(activity));
            }
            if (rows.Children.Count == 0) Header("You’re caught up on recorded edits, tests and approvals.");
            if (snapshot.More) Header("More records remain. Mark this page reviewed, then reopen to continue.");
            content.Children.Insert(content.Children.Count - 1,
                new ScrollViewer { Content = rows, MaxHeight = 430, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
            if (dialog.ShowDialog() == true) _viewModel.MarkChatReviewed(chat.Id, snapshot.ThroughRow, through);
            else navigate?.Invoke();
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { _viewModel.ReportStatus($"Could not read recent activity: {error.Message}"); }
        finally { anchor.IsEnabled = true; }
    }

    private void InspectCatchUpEvent(ActivityEvent activity)
    {
        _viewModel.SelectedEvent = activity;
        ShowTool(DetailTab);
    }
}
