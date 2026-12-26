using CodexControlCenter.Core;

namespace CodexControlCenter.Tests;

public sealed class ProjectCodeSearchTests
{
    [Fact]
    public async Task SearchesLiterallyAndRespectsIgnoreFiles()
    {
        if (ProjectCodeSearch.FindRipgrep() == null) return;
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            File.WriteAllText(Path.Combine(dir.FullName, ".ignore"), "ignored.txt\n");
            File.WriteAllText(Path.Combine(dir.FullName, "code.txt"), "a.b\naxb\n");
            File.WriteAllText(Path.Combine(dir.FullName, "ignored.txt"), "a.b");
            var search = new ProjectCodeSearch();
            var result = await search.SearchAsync(dir.FullName, "a.b");
            Assert.Null(result.Error);
            var match = Assert.Single(result.Matches);
            Assert.Equal(1, match.Line);
            Assert.Equal(1, match.Column);
            var regex = await search.SearchAsync(dir.FullName, "a.b", true);
            Assert.Equal(2, regex.Matches.Count);
            var files = await search.ListFilesAsync(dir.FullName);
            Assert.DoesNotContain(files.Files, f => f.EndsWith("ignored.txt"));
            Assert.Contains(files.Files, f => f.EndsWith("code.txt"));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task MissingDirectoryReturnsError()
    {
        var result = await new ProjectCodeSearch().SearchAsync(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString()), "x");
        Assert.NotNull(result.Error);
    }
}
