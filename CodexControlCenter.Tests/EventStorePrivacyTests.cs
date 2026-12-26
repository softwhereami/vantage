using CodexControlCenter.Core;

namespace CodexControlCenter.Tests;

public sealed class EventStorePrivacyTests
{
    [Fact]
    public async Task SessionOnlyIndexPreservesDiskAndSearchAndKeepsExistingBookmarks()
    {
        var root = Directory.CreateTempSubdirectory("vantage-index-test-").FullName;
        var path = Path.Combine(root, "events.sqlite");
        var initial = new ActivityEvent("event-1", "session-1", "UserMessage", "Original", "original disk detail", DateTimeOffset.UtcNow, null);
        try
        {
            var annotations = new SessionAnnotations(path);
            using (var disk = new EventStore(path))
            {
                await disk.InitializeAsync();
                await annotations.InitializeAsync();
                await disk.RecordLocalAsync(initial, default);
                Assert.True(await annotations.ToggleBookmarkAsync(initial.SessionId, initial.Id));
            }

            using (var temporary = new EventStore(path, sessionOnly: true))
            {
                await temporary.InitializeAsync();
                Assert.Empty(await temporary.SearchAsync("original"));
                var indexed = initial with { Title = "Temporary", Detail = "unique in memory" };
                await temporary.RecordLocalAsync(indexed, default);
                await temporary.RecordLocalAsync(indexed with { Id = "event-2", Detail = "temporary only" }, default);
                Assert.Equal("unique in memory", (await temporary.SearchAsync("unique")).Single().Detail);
                Assert.Equal(indexed.Id, (await temporary.BookmarkedAsync("session-1")).Single().Id);
            }

            using (var fresh = new EventStore(path, sessionOnly: true))
            {
                await fresh.InitializeAsync();
                Assert.Empty(await fresh.SearchAsync("unique"));
                Assert.Empty(await fresh.BookmarkedAsync("session-1"));
            }
            using var unchanged = new EventStore(path);
            await unchanged.InitializeAsync();
            Assert.Equal("original disk detail", await unchanged.DetailAsync("event-1"));
            Assert.Null(await unchanged.DetailAsync("event-2"));
            Assert.Contains("event-1", await annotations.BookmarksAsync("session-1"));
        }
        finally { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task SessionOnlyModeDoesNotCreateTheIndexPath()
    {
        var root = Directory.CreateTempSubdirectory("vantage-index-test-").FullName;
        var path = Path.Combine(root, "new", "events.sqlite");
        try
        {
            using var store = new EventStore(path, sessionOnly: true);
            await store.InitializeAsync();
            await store.RecordLocalAsync(new("id", "session", "UserMessage", "title", "detail", DateTimeOffset.UtcNow, null), default);
            Assert.Single(await store.SearchAsync("detail"));
            Assert.Empty(await store.BookmarkedAsync("session"));
            Assert.False(Directory.Exists(Path.GetDirectoryName(path)!));
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
