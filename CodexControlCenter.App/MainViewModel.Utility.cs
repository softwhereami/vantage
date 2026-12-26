using System.IO;
using CodexControlCenter.Core;

namespace CodexControlCenter.App;

public sealed partial class MainViewModel
{
    private int _utilityCalls;

    public async Task<string> AskSideQuestionAsync(string question, string? chat, string directory, string evidence,
        CancellationToken token)
    {
        var text = "Answer this side question independently. Leave the main chat and its work alone.\n\nQuestion:\n"
            + question + (evidence.Length == 0 ? "" : "\n\nRecent chat excerpts:\n" + evidence);
        var answer = await RunUtilityAsync(text, directory, isolate: true, token);
        if (chat is not null)
            RecordLocal("SideQuestion", "Side question", question + "\n\n" + answer[..Math.Min(answer.Length, 12_000)], chat);
        return answer;
    }

    public async Task<string> RunUtilityAsync(string prompt, string directory, bool isolate, CancellationToken token)
    {
        if (MonitorOnly) throw new InvalidOperationException("Turn off Monitor only to use a model.");
        if (_utilityCalls != 0) throw new InvalidOperationException("A side request is already running.");
        _utilityCalls++;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetime.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(100));
        try
        {
            await using var connection = await CodexAppServerConnection.StartAsync(timeout.Token);
            var models = await connection.ListModelsAsync();
            var model = models.Select(item => (Model: item, Rank: SmallModelRank(item.Id + " " + item.Name)))
                .Where(item => item.Rank < 3).OrderBy(item => item.Rank).Select(item => item.Model).FirstOrDefault()
                ?? throw new InvalidOperationException("The Codex account did not list a Nano, Mini, or Luna model for this request.");
            var thread = await connection.StartUtilityThreadAsync(directory, model.Id, isolate, timeout.Token);
            var effort = new[] { "minimal", "low" }.FirstOrDefault(value => model.Efforts.Contains(value, StringComparer.OrdinalIgnoreCase));
            if (MonitorOnly) throw new InvalidOperationException("Turn off Monitor only to use a model.");
            CountModelRequest();
            var answer = await connection.ReadUtilityAnswerAsync(thread, prompt, effort, timeout.Token);
            return string.IsNullOrWhiteSpace(answer) ? throw new InvalidOperationException("Codex returned no answer.") : answer;
        }
        finally { _utilityCalls--; }
    }

    private static int SmallModelRank(string name) =>
        name.Contains("nano", StringComparison.OrdinalIgnoreCase) ? 0 :
        name.Contains("mini", StringComparison.OrdinalIgnoreCase) ? 1 :
        name.Contains("luna", StringComparison.OrdinalIgnoreCase) ? 2 : 3;
}
