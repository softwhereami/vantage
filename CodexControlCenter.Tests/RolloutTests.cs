using CodexControlCenter.Core;
using Microsoft.Data.Sqlite;
using ZstdSharp;

namespace CodexControlCenter.Tests;

public sealed class RolloutTests
{
    [Fact]
    public void ParserReadsReportedWindowsWithoutInventingContextUtilization()
    {
        const string line = """
            {"timestamp":"2026-12-16T12:00:00Z","ordinal":3,"type":"event_msg","payload":{"type":"token_count","info":{"total_token_usage":{"input_tokens":120,"cached_input_tokens":40,"output_tokens":20,"reasoning_output_tokens":5},"model_context_window":200000},"rate_limits":{"primary":{"used_percent":25.5,"window_minutes":300,"resets_at":1797426000},"secondary":{"used_percent":61,"window_minutes":10080,"resets_at":1798030800}}}}
            """;
        var usage = RolloutParser.Parse("session-1", line).Usage;

        Assert.NotNull(usage);
        Assert.Equal(120, usage.InputTokens);
        Assert.Equal(200000, usage.ContextWindowTokens);
        Assert.Equal(25.5, usage.FiveHour?.UsedPercent);
        Assert.Equal(61, usage.Weekly?.UsedPercent);
    }

    [Fact]
    public async Task LinkedChatReadsEventsAndBookmarksInOrderAcrossItsPhysicalThreads()
    {
        var directory = Path.Combine(Path.GetTempPath(), "CodexControlCenter.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "events.sqlite");
            var store = new EventStore(path);
            var annotations = new SessionAnnotations(path);
            await store.InitializeAsync();
            await annotations.InitializeAsync();
            var now = DateTimeOffset.UtcNow;
            await store.RecordLocalAsync(new("root-first", "root", "UserMessage", "First", "", now, "test"), default);
            await store.RecordLocalAsync(new("tail-second", "tail", "UserMessage", "Second", "", now.AddSeconds(1), "test"), default);
            await store.RecordLocalAsync(new("root-late", "root", "SideQuestion", "Side", "", now.AddSeconds(2), "test"), default);
            await store.RecordLocalAsync(new("other", "other", "UserMessage", "Unrelated", "", now.AddSeconds(3), "test"), default);
            await annotations.ToggleBookmarkAsync("tail", "tail-second");
            string[] linked = ["root", "tail"];

            Assert.Equal(new[] { "tail-second", "root-late" }, (await store.RecentAsync(linked, 2)).Select(item => item.Id));
            Assert.Equal("tail-second", Assert.Single(await store.BookmarkedAsync(linked)).Id);
            Assert.Equal(2, (await store.CountsAsync(linked))["UserMessage"]);
            var exported = new List<string>();
            await foreach (var item in store.ReadSessionAsync(linked)) exported.Add(item.Id);
            Assert.Equal(new[] { "root-first", "tail-second", "root-late" }, exported);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ImportDeduplicatesMessagesAndIndexesSearch()
    {
        var directory = Path.Combine(Path.GetTempPath(), "CodexControlCenter.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "rollout.jsonl");
            await File.WriteAllLinesAsync(path, [
                """{"timestamp":"2026-12-16T12:00:00Z","ordinal":1,"type":"event_msg","payload":{"type":"item_completed","turn_id":"turn-1","item":{"type":"UserMessage","id":"item-1","content":[{"type":"text","text":"Check the parser"}]}}}""",
                """{"timestamp":"2026-12-16T12:00:00Z","ordinal":2,"type":"response_item","payload":{"type":"message","id":"item-1","role":"user","content":[{"type":"input_text","text":"Check the parser"}]}}""",
                """{"timestamp":"2026-12-16T12:00:01Z","ordinal":3,"type":"event_msg","payload":{"type":"item_completed","turn_id":"turn-1","item":{"type":"AgentMessage","id":"item-2","content":[{"type":"Text","text":"Parser checked."}]}}}"""
            ]);

            var file = new FileInfo(path);
            var session = new SessionInfo("session-1", "Test", directory, path, "test",
                DateTimeOffset.UtcNow, new DateTimeOffset(file.LastWriteTimeUtc, TimeSpan.Zero), false);
            var store = new EventStore(Path.Combine(directory, "test.sqlite"));
            await store.InitializeAsync();

            Assert.Equal(2, await store.ImportAsync(session, new RolloutReader()));
            Assert.Equal(0, await store.ImportAsync(session, new RolloutReader()));
            Assert.Equal(2, (await store.RecentAsync(session.Id)).Count);
            Assert.Single(await store.SearchAsync("checked"));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task PreviousIndexHydratesNativeUnifiedDiffWithoutDuplicatingTheEdit()
    {
        var directory = Path.Combine(Path.GetTempPath(), "CodexControlCenter.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "rollout.jsonl");
            var database = Path.Combine(directory, "events.sqlite");
            await File.WriteAllLinesAsync(path, [
                """{"timestamp":"2026-12-16T12:00:00Z","type":"event_msg","payload":{"type":"item_completed","item":{"type":"FileChange","id":"patch","status":"completed","changes":{"src/Example.cs":{"type":"update","unified_diff":"@@ -1,2 +1,2 @@\n-oldValue\n+newValue\n context"}}}}}"""
            ]);
            var file = new FileInfo(path);
            var now = DateTimeOffset.UtcNow;
            var session = new SessionInfo("fixture", "Test", directory, path, "test", now, now, false);
            var store = new EventStore(database);
            await store.InitializeAsync();
            await store.RecordLocalAsync(new("fixture:item:patch", "fixture", "FileChange",
                "update src/Example.cs", "update src/Example.cs", now, null), default);
            await using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database }.ToString()))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = "INSERT INTO imports VALUES ($path,$length,$ticks); INSERT INTO import_offsets VALUES($path,$length);";
                command.Parameters.AddWithValue("$path", path);
                command.Parameters.AddWithValue("$length", file.Length);
                command.Parameters.AddWithValue("$ticks", file.LastWriteTimeUtc.Ticks);
                await command.ExecuteNonQueryAsync();
            }

            var reader = new RolloutReader();
            Assert.Equal(1, await store.ImportAsync(session, reader));
            Assert.Equal(0, await store.ImportAsync(session, reader));
            var activity = Assert.Single(await store.RecentAsync([session.Id], 150, fileChangesOnly: true));
            var change = Assert.Single(RecordedFileChange.From(activity));
            Assert.Equal(("src/", "Example.cs", 1, 1), (change.DirectoryLabel, change.FileLabel, change.Added, change.Removed));
            Assert.True(change.CanPreviewUndo);
            Assert.Single(await store.SearchAsync("newValue"));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task CatchUpIncludesYearsOldEventsIndexedAfterItsWatermark()
    {
        var directory = Path.Combine(Path.GetTempPath(), "CodexControlCenter.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var store = new EventStore(Path.Combine(directory, "events.sqlite"));
            await store.InitializeAsync();
            var now = DateTimeOffset.UtcNow;
            await store.RecordLocalAsync(new("edit", "chat", "FileChange", "Edit", "update src/Fixture.cs", now, "turn"), default);
            await store.RecordLocalAsync(new("unrelated", "other", "Permission", "Other permission", "", now, "turn"), default);
            var first = await store.ReviewActivityAsync(["chat"], 0);
            Assert.Equal("edit", Assert.Single(first.Events).Id);
            await store.RecordLocalAsync(new("late", "chat", "Test", "Test completed", "result", now.AddYears(-1), "turn")
            {
                TestRun = new("dotnet test", directory, now.AddYears(-1).AddMinutes(-1))
            }, default);
            var next = await store.ReviewActivityAsync(["chat"], first.ThroughRow);
            Assert.Equal("dotnet test", Assert.Single(next.Events).TestRun?.Command);
            Assert.Empty((await store.ReviewActivityAsync(["chat"], next.ThroughRow)).Events);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task LargeLogRecoversInterruptedTailAndConcurrentRefreshIsIdempotent()
    {
        var dir = Directory.CreateTempSubdirectory("vantage-rollout-");
        try
        {
            var path = Path.Combine(dir.FullName, "large.jsonl");
            static string Line(int i) => $$$"""{"timestamp":"2026-12-16T12:00:00Z","ordinal":{{{i}}},"type":"event_msg","payload":{"type":"task_started","turn_id":"turn-{{{i}}}"}}""";
            await File.WriteAllLinesAsync(path, Enumerable.Range(1,10000).Select(Line));
            var final = Line(10001);
            await File.AppendAllTextAsync(path, final[..50]);
            var session = new SessionInfo("large","Stress",dir.FullName,path,"test",DateTimeOffset.UtcNow, DateTimeOffset.UtcNow,false);
            using var store = new EventStore(Path.Combine(dir.FullName,"test.sqlite"),sessionOnly:true);
            await store.InitializeAsync();
            var reader = new RolloutReader();
            Assert.Equal(10000,await store.ImportAsync(session,reader));
            await File.AppendAllTextAsync(path, final[50..] + "\n");
            var results = await Task.WhenAll(Enumerable.Range(0,4).Select(_ => Task.Run(() => store.ImportAsync(session,reader))));
            Assert.Equal(1,results.Sum());
            Assert.Equal(10001,(await store.CountsAsync(session.Id)).Values.Sum());
            Assert.Equal(150,(await store.RecentAsync(session.Id,150)).Select(x => x.Id).Distinct().Count());
            Assert.Empty(await store.RecentAsync("other-chat"));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task IncrementalImportRetriesIncompleteFinalRecordAndDoesNotDuplicateEvents()
    {
        var directory = Path.Combine(Path.GetTempPath(), "CodexControlCenter.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "live.jsonl");
            const string first = """{"timestamp":"2026-12-16T12:00:00Z","ordinal":1,"type":"event_msg","payload":{"type":"task_started","turn_id":"one"}}""";
            const string second = """{"timestamp":"2026-12-16T12:01:00Z","ordinal":2,"type":"event_msg","payload":{"type":"task_complete","turn_id":"one"}}""";
            await File.WriteAllTextAsync(path, first + "\n" + second[..(second.Length / 2)]);
            var file = new FileInfo(path);
            var session = new SessionInfo("session-incremental", "Live", directory, path, "test",
                DateTimeOffset.UtcNow, new DateTimeOffset(file.LastWriteTimeUtc, TimeSpan.Zero), false);
            var store = new EventStore(Path.Combine(directory, "test.sqlite"));
            await store.InitializeAsync();
            var reader = new RolloutReader();

            Assert.Equal(1, await store.ImportAsync(session, reader));
            Assert.Single(await store.RecentAsync(session.Id));
            await File.AppendAllTextAsync(path, second[(second.Length / 2)..] + "\n");
            Assert.Equal(1, await store.ImportAsync(session, reader));
            Assert.Equal(0, await store.ImportAsync(session, reader));
            Assert.Equal(2, (await store.RecentAsync(session.Id)).Count);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task CatalogFindsCompressedSessionWithoutReadingConversationText()
    {
        var directory = Path.Combine(Path.GetTempPath(), "CodexControlCenter.Tests", Guid.NewGuid().ToString("N"));
        var sessions = Path.Combine(directory, "sessions", "2026", "12", "16");
        Directory.CreateDirectory(sessions);
        try
        {
            var path = Path.Combine(sessions, "rollout.zst");
            await using (var file = File.Create(path))
            await using (var compressor = new CompressionStream(file, 3))
            await using (var writer = new StreamWriter(compressor))
            {
                await writer.WriteLineAsync("""{"timestamp":"2026-12-16T12:00:00Z","type":"session_meta","payload":{"id":"session-compressed","cwd":"C:\\project","cli_version":"0.178.0"}}""");
                await writer.WriteLineAsync("""{"timestamp":"2026-12-16T12:00:01Z","type":"event_msg","payload":{"type":"task_started"}}""");
            }
            await File.WriteAllTextAsync(Path.Combine(directory, "session_index.jsonl"),
                """{"id":"session-compressed","thread_name":"Compressed test"}""" + Environment.NewLine);

            var discovered = await new SessionCatalog(new RolloutReader()).DiscoverAsync(directory);
            var session = Assert.Single(discovered);
            Assert.Equal("Compressed test", session.Name);
            Assert.True(session.IsCompressed);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    [Trait("Category", "LocalSmoke")]
    public async Task InstalledHistoryCanBeEnumeratedWhenRequested()
    {
        if (Environment.GetEnvironmentVariable("CODEX_CONTROL_CENTER_LOCAL_SMOKE") != "1") return;
        var home = CodexPaths.Home;
        Assert.True(Directory.Exists(Path.Combine(home, "sessions")));
        var sessions = await new SessionCatalog(new RolloutReader()).DiscoverAsync(home);
        Assert.NotEmpty(sessions);
        var directory = Path.Combine(Path.GetTempPath(), "CodexControlCenter.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var store = new EventStore(Path.Combine(directory, "local-smoke.sqlite"));
            await store.InitializeAsync();
            await store.ImportAsync(sessions[0], new RolloutReader());
            Assert.NotEmpty(await store.RecentAsync(sessions[0].Id));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }
    }
}
