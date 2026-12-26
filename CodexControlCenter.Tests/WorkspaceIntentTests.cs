using CodexControlCenter.Core;

namespace CodexControlCenter.Tests;

public sealed class WorkspaceIntentTests
{
    [Theory]
    [InlineData("Show me what you’re working on.", WorkspaceAction.FollowEdits, true)]
    [InlineData("Work on this and show me what you're working on.", WorkspaceAction.FollowEdits, false)]
    [InlineData("Please follow your edits!", WorkspaceAction.FollowEdits, true)]
    [InlineData("Fix this and please show me the diff", WorkspaceAction.ReviewChanges, false)]
    [InlineData("Show subagents", WorkspaceAction.ShowSubagents, true)]
    [InlineData("Do not show me the diff.", WorkspaceAction.None, false)]
    [InlineData("Fix this and don't show me what you're working on.", WorkspaceAction.None, false)]
    [InlineData("Refactor the button labeled ‘show me the changes’", WorkspaceAction.None, false)]
    [InlineData("Explain this: ```example and show me the changes", WorkspaceAction.None, false)]
    public void RoutesOnlySupportedComposerRequests(string prompt, WorkspaceAction action, bool navigationOnly) =>
        Assert.Equal(new WorkspaceIntent(action, navigationOnly), WorkspaceIntent.FromPrompt(prompt));
}
