using CodexControlCenter.Core;

namespace CodexControlCenter.Tests;

public class VaultGraphTests
{
    [Fact]
    public void LayerCountsUseExplicitPathSegments()
    {
        Assert.Equal("RAW", VaultGraph.LayerOfPath("topic/01_RAW/evidence.md"));
        Assert.Equal("WIKI", VaultGraph.LayerOfPath("02_wiki/note.md"));
        Assert.Equal("VAULT", VaultGraph.LayerOfPath("03_VAULT/note.md"));
        Assert.Null(VaultGraph.LayerOfPath("01_RAW_backup/note.md"));
        Assert.Null(VaultGraph.LayerOfPath("other/note.md"));
    }

    [Fact]
    public void SelectedNoteEdgesResolveOnlyRealLocalUnambiguousReferences()
    {
        var source = new VaultEntry("02_WIKI/note.md", "note", false);
        VaultEntry[] entries = [source, new("01_RAW/source.md", "source", false), new("02_WIKI/peer.md", "peer", false),
            new("other/duplicate.md", "duplicate", false), new("other2/duplicate.md", "duplicate", false)];
        var edges = VaultGraph.ReferencesFrom(source,
            "[Evidence](../01_RAW/source.md) [[peer]] [[duplicate]] [escape](../../outside.md) [web](https://example.invalid) ![image](../01_RAW/source.md)", entries);
        Assert.Equal(2, edges.Count);
        Assert.Contains(edges, edge => edge.To == "01_RAW/source.md" && edge.Kind == "Reference");
        Assert.Contains(edges, edge => edge.To == "02_WIKI/peer.md");
    }

    [Fact]
    public void GraphUsesOnlyResolvedReferencesAndOwnership()
    {
        var project = Path.Combine(Path.GetTempPath(), "project");
        var a = new VaultNote(new string('a', 32), "Architecture", ["architecture"], "[[Decision]] and [[Missing]]", true, project);
        var b = new VaultNote(new string('b', 32), "Decision", ["decision"], "", false);
        var other = new VaultNote(new string('c', 32), "Hidden", [], "", false, project + "2");
        var graph = VaultGraph.Build([a, b, other], project, false);
        Assert.DoesNotContain(graph.Nodes, n => n.Id == other.Id);
        Assert.Contains(graph.Edges, e => e.From == a.Id && e.To == b.Id && e.Kind == "Reference");
        Assert.Contains(graph.Edges, e => e.From == a.Id && e.Kind == "Ownership");
        Assert.Equal("Architecture", graph.Nodes.Single(n => n.Id == a.Id).Type);
        Assert.Single(graph.Neighborhood(b.Id, 1).Edges, e => e.Kind == "Reference");
    }

    [Fact]
    public void AmbiguousTitlesDoNotCreateLinksAndNeighborhoodIsBounded()
    {
        var notes = Enumerable.Range(0, 100).Select(i => new VaultNote(i.ToString(), i < 2 ? "Duplicate" : "N" + i,
            [], i == 2 ? "[[Duplicate]]" : "", false)).ToArray();
        var graph = VaultGraph.Build(notes, null, true);
        Assert.Empty(graph.Edges);
        Assert.Equal(12, graph.Neighborhood(null, 2, 12).Nodes.Count);
        Assert.Single(graph.Neighborhood("2", 3).Nodes);
    }

    [Fact]
    public void EditingCuratedNoteRequiresNewPromotion()
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        try
        {
            var store = new VaultStore(root);
            var note = store.Save("Title", "decision", "before");
            store.Promote(note.Id);
            Assert.True(store.Update(note.Id, "Title", "decision", "before").Curated);
            Assert.False(store.Update(note.Id, "Title", "decision", "after").Curated);
            Assert.Equal("after", store.ReadNote(note.Id).Body);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
}
