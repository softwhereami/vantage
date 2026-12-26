using CodexControlCenter.Core;

namespace CodexControlCenter.Tests;

public sealed class RecordedFileUndoTests
{
    [Fact]
    public void ReversesExactHunksAndPreservesLineEndings()
    {
        const string current = "a\r\nnew\r\nc\r\nlast\r\n";
        const string diff = "@@ -1,3 +1,3 @@\n a\n-old\n+new\n c\n@@ -4 +4 @@\n-end\n+last\n";
        Assert.True(RecordedFileUndo.TryCreate(current, diff, out var restored, out _));
        Assert.Equal("a\r\nold\r\nc\r\nend\r\n", restored);
    }

    [Theory]
    [InlineData("@@ -1 +1 @@\n-old\n+different\n")]
    [InlineData("@@ -1,2 +1 @@\n-old\n+new\n")]
    [InlineData("--- /dev/null\n+++ b/file\n@@ -0,0 +1 @@\n+new\n")]
    [InlineData("@@ -1 +1 @@\n-old\n+new\n\\ No newline at end of file\n")]
    public void RejectsMismatchAndUnsupportedPatches(string diff)
    {
        Assert.False(RecordedFileUndo.TryCreate("new\n", diff, out _, out _));
    }
}
