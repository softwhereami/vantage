namespace CodexControlCenter.Core;

public sealed record GitFileStatus(string Path, char Index, char Worktree, string? OriginalPath)
{
    public bool IsUntracked => Index == '?' && Worktree == '?';
    public bool IsConflict => Index == 'U' || Worktree == 'U' ||
        (Index, Worktree) is ('A', 'A') or ('D', 'D');
    public bool IsStaged => !IsUntracked && !IsConflict && Index != ' ';
    public bool IsUnstaged => !IsUntracked && (IsConflict || Worktree != ' ');

    public string[] PathsFor(char change) => change == 'R' && OriginalPath is { } original
        ? [original, Path]
        : [Path];
}

public sealed record GitRepositoryStatus(string Root, string Branch, IReadOnlyList<GitFileStatus> Files, bool Incomplete)
{
    public static GitRepositoryStatus Parse(string root, string output, bool incomplete = false)
    {
        var branch = "";
        var files = new List<GitFileStatus>();
        var fields = output.Split('\0');
        // An unterminated field may be the tail of a truncated path.
        var count = fields.Length - 1;
        for (var index = 0; index < count; index++)
        {
            var field = fields[index];
            if (field.StartsWith("## ", StringComparison.Ordinal) && index == 0)
            {
                branch = field[3..];
                continue;
            }
            if (field.Length < 4 || field[2] != ' ' || field.StartsWith("!! ", StringComparison.Ordinal)) continue;

            var staged = field[0];
            var unstaged = field[1];
            string? original = null;
            if (staged is 'R' or 'C' || unstaged is 'R' or 'C')
            {
                if (++index >= count) break;
                original = fields[index];
            }
            files.Add(new GitFileStatus(field[3..], staged, unstaged, original));
        }

        return new GitRepositoryStatus(root, branch, files, incomplete);
    }
}
