using CodexControlCenter.Core;

namespace CodexControlCenter.Tests;

public class VaultHierarchyTests
{
    [Fact]
    public void FullGraphIncludesCollapsedAndUnpagedBranches()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            for (int i = 0; i < 140; i++)
                File.WriteAllText(Path.Combine(folder.FullName, $"file-{i}.txt"), "fixture");
            var nested = folder.CreateSubdirectory("01_RAW").CreateSubdirectory("nested");
            File.WriteAllText(Path.Combine(nested.FullName, "note.md"), "fixture");
            var workspace = new VaultWorkspace(folder.FullName);
            Assert.NotNull(workspace.ReadChildren("").NextOffset);
            var nodes = workspace.ReadHierarchy();
            Assert.Equal(144, nodes.Count);
            Assert.Contains(nodes, n => n.RelativePath == "01_RAW/nested/note.md");
            Assert.Throws<OperationCanceledException>(() => workspace.ReadHierarchy(new CancellationToken(true)));
        }
        finally { folder.Delete(true); }
    }
}
