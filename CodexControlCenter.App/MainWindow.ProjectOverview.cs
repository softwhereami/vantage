using System.Windows;
using System.Windows.Controls;
using System.IO;

namespace CodexControlCenter.App;

public partial class MainWindow
{
    private async void OpenNamedProjectOverview_Click(object sender, RoutedEventArgs e)
    {
        var id = sender is FrameworkElement { Tag: string key } ? key :
            sender is FrameworkElement { Tag: MainViewModel.NamedProject tagged } ? tagged.Id : null;
        if (_viewModel.NamedProjects.FirstOrDefault(candidate => candidate.Name == id || candidate.Id == id) is not { } project) return;
        try
        {
            var snapshot = await _viewModel.ReadProjectOverviewAsync(project.Id, CancellationToken.None);
            var content = new StackPanel();
            Action? destination = null;
            var dialog = LocalDialog(project.Name + " · Project overview", "Close", new StackPanel
            {
                Children = { new ScrollViewer { Content = content, MaxHeight = 450, VerticalScrollBarVisibility = ScrollBarVisibility.Auto } }
            });
            void Section(string title) => content.Children.Add(new TextBlock { Text = title,
                FontWeight = FontWeights.SemiBold, FontSize = 15, Margin = new Thickness(0, 10, 0, 4) });
            void Line(string text) => content.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 2, 0, 3) });
            void ResumeLink(string text, Action action)
            {
                var link = new Button { Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap },
                    Style = (Style)FindResource("QuietButton"), HorizontalContentAlignment = HorizontalAlignment.Left };
                link.Click += (_, _) => { destination = action; dialog.DialogResult = false; };
                content.Children.Add(link);
            }
            void OpenChat(string id)
            {
                if (_viewModel.Sessions.FirstOrDefault(chat => chat.Id == id) is not { } session)
                {
                    _viewModel.ReportStatus("That chat is outside the current session list. Clear the session filter and try again.");
                    return;
                }
                _viewModel.SelectedSession = session;
                ShowTool(ConversationTab);
            }
            if (snapshot.LastChat is { } last)
            {
                var resume = _viewModel.ResumeFor(last.Id);
                Section("Resume");
                ResumeLink(last.Name, () => OpenChat(last.Id));
                if (!string.IsNullOrWhiteSpace(resume.Draft))
                    ResumeLink("Continue saved draft", () =>
                    {
                        OpenChat(last.Id);
                        if (_viewModel.SelectedSession?.Id == last.Id) PromptField.Focus();
                    });
                if (resume.File is { } file && resume.Line > 0)
                    ResumeLink($"{Path.GetFileName(file)} · line {resume.Line}", () =>
                    {
                        OpenChat(last.Id);
                        if (_viewModel.SelectedSession?.Id == last.Id) OpenConversationFile(file, resume.Line);
                    });
            }
            Section("Active chats");
            if (snapshot.ActiveChats.Count == 0) Line("No app-managed chats are connected.");
            foreach (var chat in snapshot.ActiveChats) Line($"{chat.Session.Name} · {chat.Status}");
            Section("Pending approvals");
            var approvals = _approvals.Where(item => item.ThreadId is { } thread && snapshot.ThreadNames.ContainsKey(thread)
                && item.Connection.IsApprovalPending(item.Request)).ToArray();
            if (approvals.Length == 0) Line("No pending approvals.");
            foreach (var approval in approvals)
                ResumeLink($"{snapshot.ThreadNames[approval.ThreadId!]} · {approval.Title}", () =>
                {
                    if (_viewModel.ProjectChatForThread(project.Id, approval.ThreadId!) is { } id) OpenChat(id);
                    if (IsSelectedApproval(approval) && approval.Connection.IsApprovalPending(approval.Request))
                    {
                        ApprovalList.SelectedItem = approval;
                        InlineApproval.BringIntoView();
                    }
                });
            Section("Recent recorded file changes");
            if (snapshot.FileChanges.Count == 0) Line("No recent file changes found in the local records.");
            foreach (var change in snapshot.FileChanges)
            {
                var name = snapshot.ThreadNames.GetValueOrDefault(change.SessionId) ?? "Chat";
                var file = change.TryGetEditedFile(out var path, out _) ? path : change.Title;
                Line($"{file} · {name} · {change.Timestamp.LocalDateTime:g}");
            }
            dialog.ShowDialog();
            destination?.Invoke();
        }
        catch (Exception error) { _viewModel.ReportStatus($"Could not read project overview: {error.Message}"); }
    }
}
