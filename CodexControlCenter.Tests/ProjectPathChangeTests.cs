using CodexControlCenter.Core;
using Microsoft.Data.Sqlite;

namespace CodexControlCenter.Tests;

public sealed class ProjectPathChangeTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("control-path-changes-");

    [Fact]
    public void ReopenedJournalKeepsExactRenamePairsAndConsumesOnlyTheAcceptedSnapshot()
    {
        var directory = _folder.FullName;
        var database = Path.Combine(directory, "journal.sqlite");
        var changes = new ProjectPathChanges(database);
        var oldPath = Path.Combine(directory, "old.txt");
        var middle = Path.Combine(directory, "middle.txt");
        var destination = Path.Combine(directory, "destination.txt");
        changes.Record("chat-A", oldPath, middle, ProjectPathChangeKind.Rename);
        changes.Record("chat-A", oldPath, middle, ProjectPathChangeKind.Rename);
        changes.Record("chat-A", middle, destination, ProjectPathChangeKind.Rename);
        changes.Record("chat-B", oldPath, destination, ProjectPathChangeKind.FolderOverride);

        var reopened = new ProjectPathChanges(database);
        var submitted = reopened.Prepare("chat-A");
        Assert.Equal(2, submitted.EntryIds.Count);
        Assert.Contains("old.txt\" → \"", submitted.Text);
        Assert.Contains("middle.txt\" → \"", submitted.Text);
        Assert.Contains("destination.txt\"", submitted.Text);
        Assert.DoesNotContain("selection changed", submitted.Text);

        changes.Record("chat-A", destination, Path.Combine(directory, "arrived-during-send.txt"), ProjectPathChangeKind.Rename);
        reopened.Consume(submitted);
        Assert.Single(changes.Prepare("chat-A").EntryIds);
        Assert.Contains("arrived-during-send.txt", changes.Prepare("chat-A").Text);
        Assert.Contains("Project folder selection changed", changes.Prepare("chat-B").Text);
    }

    [Fact]
    public void AttachmentSizeIsBoundedAndLeavesUnsentEntriesQueued()
    {
        var changes = new ProjectPathChanges(Path.Combine(_folder.FullName, "journal.sqlite"));
        for (var index = 0; index < 20; index++)
        {
            var oldPath = Path.Combine(_folder.FullName, $"{index}-{new string('a', 190)}");
            var newPath = Path.Combine(_folder.FullName, $"{index}-{new string('b', 190)}");
            changes.Record("chat", oldPath, newPath, ProjectPathChangeKind.Rename);
        }

        var first = changes.Prepare("chat");
        Assert.InRange(first.Text.Length, 1, 3000);
        Assert.InRange(first.EntryIds.Count, 1, 11);
        changes.Consume(first);
        Assert.NotEmpty(changes.Prepare("chat").EntryIds);
    }

    [Fact]
    public void WatcherPathsMustStayInTheProjectAndOutsideGeneratedDirectories()
    {
        var project = _folder.CreateSubdirectory("project").FullName;
        var source = Path.Combine(project, "source");
        var destination = Path.Combine(project, "destination");
        Assert.True(ProjectPathChanges.CanTrackFolder(project));
        Assert.True(ProjectPathChanges.IsObservedRename(project, source, destination));
        Assert.False(ProjectPathChanges.IsObservedRename(project, source, Path.Combine(_folder.FullName, "outside")));
        Assert.False(ProjectPathChanges.IsObservedRename(project, Path.Combine(project, ".git", "config"), destination));
        Assert.False(ProjectPathChanges.IsObservedRename(project, source, Path.Combine(project, "src", "node_modules", "temp")));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        _folder.Delete(recursive: true);
    }
}
