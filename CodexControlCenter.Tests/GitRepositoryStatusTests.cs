using CodexControlCenter.Core;

namespace CodexControlCenter.Tests;

public sealed class GitRepositoryStatusTests
{
    [Fact]
    public void ReadsStagedUnstagedAndUntrackedPaths()
    {
        var status = GitRepositoryStatus.Parse("repo",
            "## main...origin/main [ahead 2]\0MM src/both.cs\0 D removed.txt\0?? new file.txt\0!! ignored.txt\0");

        Assert.Equal("main...origin/main [ahead 2]", status.Branch);
        Assert.Collection(status.Files,
            file =>
            {
                Assert.Equal("src/both.cs", file.Path);
                Assert.True(file.IsStaged);
                Assert.True(file.IsUnstaged);
            },
            file =>
            {
                Assert.False(file.IsStaged);
                Assert.True(file.IsUnstaged);
                Assert.Equal('D', file.Worktree);
            },
            file =>
            {
                Assert.Equal("new file.txt", file.Path);
                Assert.True(file.IsUntracked);
                Assert.False(file.IsStaged);
                Assert.False(file.IsUnstaged);
            });
    }

    [Fact]
    public void UsesDestinationFirstForRenamesAndConsumesCopySources()
    {
        var status = GitRepositoryStatus.Parse("repo",
            "## main\0RM current ↔ file.cs\0old → file.cs\0C  copy.cs\0src.cs\0 M next.cs\0");

        Assert.Equal(3, status.Files.Count);
        var renamed = status.Files[0];
        Assert.Equal("current ↔ file.cs", renamed.Path);
        Assert.Equal("old → file.cs", renamed.OriginalPath);
        Assert.Equal(new[] { "old → file.cs", "current ↔ file.cs" }, renamed.PathsFor(renamed.Index));
        Assert.Equal(new[] { renamed.Path }, renamed.PathsFor(renamed.Worktree));
        Assert.Equal(new[] { "copy.cs" }, status.Files[1].PathsFor(status.Files[1].Index));
        Assert.Equal("next.cs", status.Files[2].Path);
    }

    [Theory]
    [InlineData("DD")]
    [InlineData("AU")]
    [InlineData("UD")]
    [InlineData("UA")]
    [InlineData("DU")]
    [InlineData("AA")]
    [InlineData("UU")]
    public void PresentsMergeConflictsAsUnstaged(string code)
    {
        var status = GitRepositoryStatus.Parse("repo", $"{code} conflict.txt\0");
        var file = Assert.Single(status.Files);
        Assert.True(file.IsConflict);
        Assert.False(file.IsStaged);
        Assert.True(file.IsUnstaged);
    }

    [Fact]
    public void DiscardsIncompleteTrailingRenameWithoutLosingCompletePaths()
    {
        var status = GitRepositoryStatus.Parse("repo", "?? complete.txt\0R  new name.txt\0partial", incomplete: true);

        Assert.True(status.Incomplete);
        Assert.Equal("complete.txt", Assert.Single(status.Files).Path);
    }
}
