using CodexControlCenter.Core;
using Microsoft.Data.Sqlite;

namespace CodexControlCenter.Tests;

public sealed class SessionAnnotationsTests
{
    [Fact]
    public async Task AnnotationsAndBookmarksPersistIndependentlyAcrossSessions()
    {
        var path = Path.GetTempFileName();
        var connectionString = new SqliteConnectionStringBuilder { DataSource = path }.ToString();
        using var db = new SqliteConnection(connectionString);
        try
        {
            var store = new SessionAnnotations(path);
            await store.InitializeAsync();
            var value = new SessionAnnotation("Release", true, false, "Don't forget\nline two");
            await store.SaveAsync("a", value);
            await store.SaveAsync("b", value);
            await store.SaveAsync("b", value with { Archived = true });
            Assert.True(await store.ToggleBookmarkAsync("a", "one"));
            Assert.True(await store.ToggleBookmarkAsync("b", "one"));

            var reopened = new SessionAnnotations(path);
            await reopened.InitializeAsync();
            Assert.True((await reopened.LoadAsync())["b"].Archived);
            Assert.False(await reopened.ToggleBookmarkAsync("a", "one"));
            Assert.Empty(await reopened.BookmarksAsync("a"));
            Assert.Equal("one", Assert.Single(await reopened.BookmarksAsync("b")));
            await Assert.ThrowsAsync<ArgumentException>(() =>
                reopened.SaveAsync("a", value with { Notes = new string('x', SessionAnnotations.MaxNotesLength + 1) }));

            await db.OpenAsync();
            await using var command = db.CreateCommand();
            command.CommandText = "UPDATE session_annotations SET pinned='bad' WHERE session_id='b'";
            await command.ExecuteNonQueryAsync();
            Assert.Equal(value, Assert.Single(await reopened.LoadAsync()).Value);
        }
        finally
        {
            db.Close();
            SqliteConnection.ClearPool(db);
            File.Delete(path);
        }
    }
}
