namespace CodexControlCenter.Core;

public enum WorkspaceAction { None, FollowEdits, ReviewChanges, ShowSubagents }

public readonly record struct WorkspaceIntent(WorkspaceAction Action, bool NavigationOnly)
{
    private static readonly (string Phrase, WorkspaceAction Action)[] Phrases =
    [
        ("show me what you're working on", WorkspaceAction.FollowEdits),
        ("show me what you are working on", WorkspaceAction.FollowEdits),
        ("show me while you work", WorkspaceAction.FollowEdits),
        ("follow your edits", WorkspaceAction.FollowEdits),
        ("open the editor and follow", WorkspaceAction.FollowEdits),
        ("show me the diff", WorkspaceAction.ReviewChanges),
        ("show me the changes", WorkspaceAction.ReviewChanges),
        ("open code changes", WorkspaceAction.ReviewChanges),
        ("show me the subagents", WorkspaceAction.ShowSubagents),
        ("show subagents", WorkspaceAction.ShowSubagents)
    ];

    public static WorkspaceIntent FromPrompt(string prompt)
    {
        if (prompt.Contains("```", StringComparison.Ordinal)) return default;
        var text = prompt.Trim().TrimEnd('.', '!', '?').TrimEnd().Replace('’', '\'');
        var command = text.StartsWith("please ", StringComparison.OrdinalIgnoreCase) ? text[7..] : text;
        foreach (var (phrase, action) in Phrases)
        {
            if (command.Equals(phrase, StringComparison.OrdinalIgnoreCase)) return new(action, true);
            if (text.EndsWith(" and " + phrase, StringComparison.OrdinalIgnoreCase) ||
                text.EndsWith(" and please " + phrase, StringComparison.OrdinalIgnoreCase)) return new(action, false);
        }
        return default;
    }
}
