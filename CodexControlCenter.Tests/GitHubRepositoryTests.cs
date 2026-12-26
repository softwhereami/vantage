using CodexControlCenter.Core;

namespace CodexControlCenter.Tests;

public sealed class GitHubRepositoryTests
{
    [Theory]
    [InlineData("https://user:secret@github.com/foo/Bar.git", "foo/Bar")]
    [InlineData("git@github.com:org-name/repo_2.git", "org-name/repo_2")]
    [InlineData("ssh://git@github.com:22/foo/.github/", "foo/.github")]
    [InlineData("https://GITHUB.COM/foo/Bar", "foo/Bar")]
    [InlineData("https://github.com.fake/foo/Bar", null)]
    [InlineData("https://github.com@fake.com/foo/Bar", null)]
    [InlineData("https://github.com/foo/..", null)]
    [InlineData("git@github.com:org/repo?extra", null)]
    [InlineData("https://github.com/foo/repo/extra", null)]
    public void ExtractsOnlyGitHubRepository(string origin, string? expected) =>
        Assert.Equal(expected, GitHubRepositoryReader.ParseOrigin(origin));
}
