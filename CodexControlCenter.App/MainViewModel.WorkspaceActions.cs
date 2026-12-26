using CodexControlCenter.Core;

namespace CodexControlCenter.App;

public sealed partial class MainViewModel
{
    public event Action<string, WorkspaceAction, Guid?>? WorkspaceActionRequested;
    public event Action<string, Guid>? ControlledFollowFinished;

    public void ShowRequestedWorkspace(WorkspaceAction action)
    {
        if (SelectedSession is { } chat) WorkspaceActionRequested?.Invoke(chat.Id, action, null);
    }

    private void RequestWorkspaceView(string chatId, WorkspaceAction action, SessionControl? state = null, bool startsTurn = false)
    {
        if (action == WorkspaceAction.None) return;
        if (action != WorkspaceAction.FollowEdits || state is null || !startsTurn && state.ActiveTurn is null) return;
        Guid? follow = null;
        if (action == WorkspaceAction.FollowEdits && state is not null && (startsTurn || state.ActiveTurn is not null))
        {
            if (startsTurn || state.FollowTurnId != state.ActiveTurn || state.ControlledFollow is null)
                state.ControlledFollow = Guid.NewGuid();
            state.FollowTurnId = startsTurn ? null : state.ActiveTurn;
            follow = state.ControlledFollow;
        }
        WorkspaceActionRequested?.Invoke(chatId, action, follow);
    }

    private void EndControlledFollow(SessionControl state)
    {
        if (state.ControlledFollow is not { } follow) return;
        state.ControlledFollow = null;
        state.FollowTurnId = null;
        ControlledFollowFinished?.Invoke(state.ChatId, follow);
    }
}
