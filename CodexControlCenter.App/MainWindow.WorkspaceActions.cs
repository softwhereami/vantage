using System.Windows;
using CodexControlCenter.Core;

namespace CodexControlCenter.App;

public partial class MainWindow
{
    private readonly Dictionary<string, (Guid Turn, bool Enabled, bool WasFollowing)> _controlledFollows = new();
    private bool _updatingFollowToggle;

    private void ShowRequestedWorkspace(string chatId, WorkspaceAction action, Guid? follow)
    {
        if (_viewModel.SelectedSession?.Id != chatId) return;
        switch (action)
        {
            case WorkspaceAction.FollowEdits:
                if (follow is { } turn)
                {
                    var wasFollowing = _controlledFollows.TryGetValue(chatId, out var existing)
                        ? existing.WasFollowing : FollowFiles.IsChecked == true;
                    var visible = EditorTab.IsSelected && DevelopmentView.IsVisible;
                    _controlledFollows[chatId] = (turn, visible, wasFollowing);
                    RefreshControlledFollowToggle();
                    if (visible) { FollowFiles.IsChecked = true; ScheduleEditorFollow(); }
                    else _viewModel.ReportStatus("Follow requested. Choose Controlled Follow to open the editor.");
                    return;
                }
                OpenEditorForFollow();
                _viewModel.ReportStatus("Following recorded file changes.");
                break;
            case WorkspaceAction.ReviewChanges:
                ShowTool(GitTab);
                SourceControlRecordedTab.IsSelected = true;
                break;
            case WorkspaceAction.ShowSubagents:
                ShowTool(AgentsTab);
                break;
        }
    }

    private void OpenEditorForFollow()
    {
        _lastFollowedChange = null;
        FollowFiles.IsChecked = true;
        ShowTool(EditorTab);
        ShowNavigation(filesOnly: true);
        ScheduleEditorFollow();
    }

    private void FinishControlledFollow(string chatId, Guid follow)
    {
        if (!_controlledFollows.TryGetValue(chatId, out var state) || state.Turn != follow) return;
        _controlledFollows.Remove(chatId);
        RefreshControlledFollowToggle();
        if (state.Enabled && _viewModel.SelectedSession?.Id == chatId)
        {
            FollowFiles.IsChecked = state.WasFollowing;

        }
    }

    private void RefreshControlledFollowToggle()
    {
        _updatingFollowToggle = true;
        try
        {
            var state = _controlledFollows.GetValueOrDefault(_viewModel.SelectedSession?.Id ?? "");
            var visible = state.Turn != Guid.Empty;
            ControlledFollowToggle.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            ControlledFollowToggle.IsChecked = visible && state.Enabled;
        }
        finally { _updatingFollowToggle = false; }
    }

    private void ControlledFollow_Changed(object sender, RoutedEventArgs e)
    {
        if (_updatingFollowToggle || _viewModel.SelectedSession?.Id is not { } chatId ||
            !_controlledFollows.TryGetValue(chatId, out var state)) return;
        var enabled = ControlledFollowToggle.IsChecked == true;
        _controlledFollows[chatId] = (state.Turn, enabled, state.WasFollowing);
        if (enabled) OpenEditorForFollow();
        else FollowFiles.IsChecked = false;
    }
}
