using CodexControlCenter.Core;

namespace CodexControlCenter.Tests;

public class VaultStoreTests
{
    [Fact]
    public void ScopedSearchRanksProjectAndDoesNotReturnOtherProjectsOrFullNotes()
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        try
        {
            var store = new VaultStore(root);
            var a = Path.Combine(root, "a");
            var b = Path.Combine(root, "b");
            var global = store.Save("needle", "", "Shared material.");
            var own = store.Save("Project decision", "", "Find the needle here.", a);
            store.Save("needle", "", "Different project's content.", b);
            var matches = store.SearchScoped("needle", a, false, CancellationToken.None);
            Assert.Equal(new[] { own.Id, global.Id }, matches.Select(n => n.Id));
            Assert.All(matches, note => Assert.Empty(note.Body));
            Assert.Equal("Find the needle here.", store.ReadNote(own.Id).Body);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public void SearchRanksAndPromotionPersists()
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        try
        {
            var store = new VaultStore(root);
            var body = store.Save("Other", "", "needle");
            var tag = store.Save("Tagged", "needle", "");
            var title = store.Save("needle", "", "Markdown **text**");
            Assert.Equal(new[] { title.Id, tag.Id, body.Id }, store.Search("needle").Select(n => n.Id));
            Assert.False(title.Curated);
            store.Promote(title.Id);
            Assert.True(new VaultStore(root).Read().Single(n => n.Id == title.Id).Curated);
            Assert.Throws<FileNotFoundException>(() => store.Promote("../bad"));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
}
