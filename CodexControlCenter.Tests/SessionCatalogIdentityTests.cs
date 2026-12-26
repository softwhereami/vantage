using CodexControlCenter.Core;

namespace CodexControlCenter.Tests;

public sealed class SessionCatalogIdentityTests : IDisposable
{
    private readonly DirectoryInfo _home = Directory.CreateTempSubdirectory("control-center-identity-");
    private readonly SessionCatalog _catalog = new(new RolloutReader());

    [Fact]
    public async Task ChildIdentityComesFromTheRolloutEvenWhenNamesMatch()
    {
        await WriteAsync("first", """{"type":"session_meta","payload":{"id":"agent-001","thread_source":"subagent","agent_nickname":"Scout","source":{"subagent":{"thread_spawn":{"parent_thread_id":"parent-1","agent_path":"/root/search","agent_role":"explorer","depth":1}}}}}""");
        await WriteAsync("second", """{"type":"session_meta","payload":{"id":"agent-002","source":{"subAgent":{"threadSpawn":{"parentThreadId":"parent-2","agentPath":"/root/review","agentNickname":"Scout"}}}}}""");

        var children = (await _catalog.DiscoverAsync(_home.FullName)).ToDictionary(session => session.Id);
        Assert.Equal(2, children.Count);
        Assert.All(children.Values, child =>
        {
            Assert.True(child.IsSubagent);
            Assert.Equal("Scout", child.AgentNickname);
            Assert.Equal("Scout", child.Name);
        });
        Assert.Equal("parent-1", children["agent-001"].ParentThreadId);
        Assert.Equal("explorer", children["agent-001"].AgentRole);
        Assert.Equal("/root/search", children["agent-001"].AgentPath);
        Assert.Equal("parent-2", children["agent-002"].ParentThreadId);
        Assert.Equal("/root/review", children["agent-002"].AgentPath);
    }

    [Fact]
    public async Task FirstUserTitleSkipsOtherModernContentAndTracksOfficialRenames()
    {
        await WriteAsync("root",
            """{"type":"session_meta","payload":{"id":"root-001","source":"vscode","thread_source":"user"}}""",
            """{"type":"response_item","payload":{"type":"message","role":"user","content":[{"type":"input_text","text":"# AGENTS.md instructions\nPrivate policy"}],"internal_chat_message_metadata_passthrough":{"content_item_kinds":["agents_md.instructions"]}}}""",
            """{"type":"response_item","payload":{"type":"message","role":"user","content":[{"type":"input_text","text":"Background context"},{"type":"input_text","text":"Fix the project explorer\nThen verify navigation"}],"internal_chat_message_metadata_passthrough":{"content_item_kinds":["environments.environment_context","user.text"]}}}""",
            """{"type":"event_msg","payload":{"type":"user_message","message":"Later request"}}""");

        var session = Assert.Single(await _catalog.DiscoverAsync(_home.FullName));
        Assert.False(session.IsSubagent);
        Assert.Equal("Fix the project explorer", session.Name);

        await File.WriteAllLinesAsync(Path.Combine(_home.FullName, "session_index.jsonl"),
            ["""{"id":"root-001","thread_name":"Explorer work"}""",
             """{"id":"root-001","thread_name":null}""", """{"id":42,"thread_name":"Malformed"}"""]);
        Assert.Equal("Explorer work", Assert.Single(await _catalog.DiscoverAsync(_home.FullName)).Name);
    }

    [Fact]
    public async Task ProvisionalNameKeepsAnEmptyChatVisibleAndYieldsToTheFirstMessage()
    {
        const string metadata = """{"type":"session_meta","payload":{"id":"blank-001","source":"cli"}}""";
        await WriteAsync("blank", metadata);
        await File.WriteAllLinesAsync(Path.Combine(_home.FullName, "session_index.jsonl"),
            ["""{"id":"blank-001","thread_name":"New Control Center session"}"""]);
        Assert.Equal("New session", Assert.Single(await _catalog.DiscoverAsync(_home.FullName)).Name);

        await WriteAsync("blank", metadata,
            """{"type":"event_msg","payload":{"type":"user_message","message":"Fix connection recovery"}}""");
        Assert.Equal("Fix connection recovery", Assert.Single(await _catalog.DiscoverAsync(_home.FullName)).Name);
    }

    [Fact]
    public async Task LegacyTitleSkipsWrappersAndUsesNamedFallbackWhenEmpty()
    {
        await WriteAsync("legacy",
            """{"type":"session_meta","payload":{"id":"legacy001","source":"cli"}}""",
            """{"type":"response_item","payload":{"type":"message","role":"user","content":[{"type":"input_text","text":"<environment_context>Private location</environment_context>"}]}}""",
            """{"type":"event_msg","payload":{"type":"user_message","message":"# AGENTS.md instructions\nPrivate policy"}}""",
            """{"type":"event_msg","payload":{"type":"user_message","message":"Restore the draft"}}""");
        await WriteAsync("empty",
            """{"type":"session_meta","payload":{"id":"empty-001","source":"cli"}}""",
            """{"type":"response_item","payload":{"type":"message","role":"user","content":[{"type":"input_text","text":"<external_codex_apps_open_page>UI event</external_codex_apps_open_page>"}]}}""",
            """{"type":"event_msg","payload": """);

        var sessions = (await _catalog.DiscoverAsync(_home.FullName)).ToDictionary(session => session.Id);
        Assert.Equal("Restore the draft", sessions["legacy001"].Name);
        Assert.Equal("Session empty-00", sessions["empty-001"].Name);
    }

    private Task WriteAsync(string name, params string[] records)
    {
        var directory = Directory.CreateDirectory(Path.Combine(_home.FullName, "sessions"));
        return File.WriteAllLinesAsync(Path.Combine(directory.FullName, $"rollout-{name}.jsonl"), records);
    }

    public void Dispose() => _home.Delete(recursive: true);
}
