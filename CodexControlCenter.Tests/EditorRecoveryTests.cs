using CodexControlCenter.Core;

namespace CodexControlCenter.Tests;

public sealed class EditorRecoveryTests
{
    [Fact]
    public async Task RestorePreservesFingerprintAndDoesNotWriteOriginal()
    {
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "source.txt");
            await File.WriteAllTextAsync(path, "original");
            var files = new EditorFileService();
            var original = await files.OpenAsync(path);
            var store = new EditorRecoveryStore(Path.Combine(directory, "recovery"), x => (byte[])x.Clone(), x => x);
            store.Save(original, "unsaved");
            var recovered = Assert.Single(store.Load());
            Assert.Equal("unsaved", recovered.Text);
            Assert.Equal("original", await File.ReadAllTextAsync(path));
            await File.WriteAllTextAsync(path, "external");
            Assert.Equal(SaveOutcome.Conflict, (await files.SaveAsync(original with { DiskHash = recovered.DiskHash }, recovered.Text)).Outcome);
            store.Delete(path);
            Assert.Empty(store.Load());
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public void ReplacingSnapshotKeepsOnlyLatest()
    {
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        try
        {
            var store = new EditorRecoveryStore(directory, x => (byte[])x.Clone(), x => x);
            var file = new EditorFile(Path.Combine(Path.GetTempPath(), "example.txt"), "", "hash", false, "\n");
            store.Save(file, "first");
            store.Save(file, "second");
            Assert.Equal("second", Assert.Single(store.Load()).Text);
            Assert.Throws<InvalidDataException>(() => store.Save(file, new string('x', 7 * 1024 * 1024)));
            Assert.Equal("second", Assert.Single(store.Load()).Text);
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); }
    }
}
