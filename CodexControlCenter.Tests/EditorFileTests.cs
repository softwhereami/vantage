using System.Text;
using CodexControlCenter.Core;

namespace CodexControlCenter.Tests;

public sealed class EditorFileTests
{
    [Fact]
    public async Task CopyNeverOverwritesExistingFileOrChangesOriginal()
    {
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var original = Path.Combine(directory, "original.txt");
            var copy = Path.Combine(directory, "copy.txt");
            await File.WriteAllTextAsync(original, "original");
            var files = new EditorFileService();
            var opened = await files.OpenAsync(original);
            await files.SaveCopyAsync(opened, "edited", copy);
            await Assert.ThrowsAnyAsync<IOException>(() => files.SaveCopyAsync(opened, "overwrite", copy));
            Assert.Equal("original", await File.ReadAllTextAsync(original));
            Assert.Equal("edited", await File.ReadAllTextAsync(copy));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }
    [Fact]
    public async Task SavePreservesEncodingAndBlocksExternalOverwrite()
    {
        var directory = Path.Combine(Path.GetTempPath(), "CodexControlCenter.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "code.cs");
            await File.WriteAllBytesAsync(path, [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes("one\r\ntwo\r\n")]);
            var files = new EditorFileService();
            var opened = await files.OpenAsync(path);
            Assert.True(opened.Utf8Bom);
            Assert.Equal("\r\n", opened.LineEnding);

            var first = await files.SaveAsync(opened, "one\nchanged\n");
            Assert.Equal(SaveOutcome.Saved, first.Outcome);
            Assert.Equal("one\r\nchanged\r\n", (await files.OpenAsync(path)).Text);

            await File.WriteAllTextAsync(path, "external version");
            var conflict = await files.SaveAsync(opened with { DiskHash = first.DiskHash! }, "my unsaved edit");
            Assert.Equal(SaveOutcome.Conflict, conflict.Outcome);
            Assert.Equal("external version", await File.ReadAllTextAsync(path));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task BinaryFilesAreRejectedBeforeCreatingEditorBuffer()
    {
        var path = Path.GetTempFileName();
        try
        {
            await File.WriteAllBytesAsync(path, [1, 0, 2]);
            await Assert.ThrowsAsync<InvalidDataException>(() => new EditorFileService().OpenAsync(path));
        }
        finally { File.Delete(path); }
    }
}
