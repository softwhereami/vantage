using System.Text.Json;
using CodexControlCenter.Core;

namespace CodexControlCenter.Tests;

public sealed class TestFreshnessTests
{
    [Theory]
    [InlineData("dotnet test")]
    [InlineData("dotnet test tests/Project.csproj")]
    public void SupportsPlainProjectTest(string command)
    {
        Assert.True(TestFreshness.TryParseDotnetTest(command, out var arguments));
        Assert.Equal("test", arguments[0]);
    }

    [Theory]
    [InlineData("dotnet test --no-build")]
    [InlineData("dotnet test --no-restore")]
    [InlineData("dotnet test; other-command")]
    [InlineData("dotnet test & other-command")]
    [InlineData("dotnet test ../Project.csproj")]
    [InlineData("dotnet test C:\\Other\\Project.csproj")]
    [InlineData("dotnet test tests/Project.csproj\nother-command")]
    public void RejectsNonExactReplay(string command) =>
        Assert.False(TestFreshness.TryParseDotnetTest(command, out _));

    [Fact]
    public void CapturesOriginalCommandAndExactWorkingDirectoryOnlyWhenEligible()
    {
        var finish = new DateTimeOffset(2026, 12, 20, 13, 0, 0, TimeSpan.Zero);
        var supported = Parse("dotnet test tests/Project.csproj");
        var metadata = Assert.IsType<RecordedTestRun>(supported.TestRun);
        Assert.Equal("dotnet test tests/Project.csproj", metadata.Command);
        Assert.Equal(@"C:\Projects\Nested", metadata.WorkingDirectory);
        Assert.Equal(finish.AddSeconds(-5), metadata.StartedAt);

        var unsupported = Parse("dotnet test --no-build");
        Assert.True(TestFreshness.IsTestResult(unsupported));
        Assert.Null(unsupported.TestRun);
        Assert.Null(Parse("dotnet test", cwd: null).TestRun);

        ActivityEvent Parse(string command, string? cwd = @"C:\Projects\Nested") =>
            LiveActivityParser.Parse("item/completed", JsonSerializer.SerializeToElement(new
            {
                threadId = "chat", turnId = "turn",
                item = new { type = "commandExecution", id = "item", command, cwd, durationMs = 5000, exitCode = 0 }
            }), finish)!;
    }

    [Fact]
    public void EditDuringTestCanMakeResultStale()
    {
        var finish = new DateTimeOffset(2026, 12, 20, 13, 0, 0, TimeSpan.Zero);
        var test = new ActivityEvent("test", "chat", "Test", "Result", "dotnet test\nExit code: 0", finish, null)
        {
            TestRun = new("dotnet test", @"C:\Projects\Nested", finish.AddSeconds(-15))
        };
        var edit = new ActivityEvent("edit", "chat", "FileChange", "Several edits",
            "add other/file.txt\n\n delete unrelated", finish.AddSeconds(-5), null);
        Assert.True(TestFreshness.MayBeStale(test, edit));
        Assert.False(TestFreshness.MayBeStale(test with { TestRun = null }, edit));
        Assert.False(TestFreshness.MayBeStale(test, edit with { Id = "edit:started" }));
    }

    [Fact]
    public async Task TestMetadataSurvivesRoundTripAndOldRecordsRemainAvailable()
    {
        var directory = Directory.CreateTempSubdirectory("control-center-tests-");
        try
        {
            var store = new EventStore(Path.Combine(directory.FullName, "activity.db"));
            await store.InitializeAsync();
            await store.InitializeAsync();
            var finish = DateTimeOffset.UtcNow;
            var test = new ActivityEvent("test", "chat", "Test", "Result", "dotnet test\nExit code: 0", finish, null)
            {
                TestRun = new("dotnet test", @"C:\Projects\Nested", finish.AddSeconds(-2))
            };
            var old = test with { Id = "old", TestRun = null };
            await store.RecordLocalAsync(test, CancellationToken.None);
            await store.RecordLocalAsync(old, CancellationToken.None);
            var results = await store.RecentAsync("chat");
            Assert.Equal(test.TestRun, results.Single(item => item.Id == "test").TestRun);
            Assert.Null(results.Single(item => item.Id == "old").TestRun);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            directory.Delete(recursive: true);
        }
    }
}
