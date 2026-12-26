using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using CodexControlCenter.Core;

namespace CodexControlCenter.App;

public partial class MainWindow
{
    private bool PrepareAgents(IReadOnlyList<AgentProfile> profiles)
    {
        if (_viewModel.SelectedSession is not { IsSubagent:false } chat || profiles.Count == 0)
        { _viewModel.ReportStatus("Choose a parent chat before assigning tasks."); return false; }
        var existing = CurrentAgentPlan;
        var access = _viewModel.AccessMode;
        var project = _viewModel.ProjectDirectory;
        var parallel = new ComboBox { ItemsSource = Enumerable.Range(1,profiles.Count).ToArray(),
            SelectedItem = Math.Min(profiles.Count,existing?.RequestedConcurrency ?? 1), MinWidth=65 };
        AutomationProperties.SetName(parallel,"Requested maximum concurrent subagents");
        var tasks = new Dictionary<Guid,TextBox>();
        var content = new StackPanel();
        TextBlock Label(string text) => new() { Text=text,TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,3,0,4) };
        foreach (var profile in profiles)
        {
            if (tasks.ContainsKey(profile.Id)) { _viewModel.ReportStatus("Duplicate template ID. Review the saved profiles."); return false; }
            var heading = Label($"{profile.Name}  /  {profile.Role}");
            heading.SetResourceReference(TextBlock.ForegroundProperty,"Accent");
            content.Children.Add(heading);
            string Describe(string? field) => string.IsNullOrWhiteSpace(field) ? "unspecified" : field;
            content.Children.Add(Label($"Model {Describe(profile.Model)} · effort {Describe(profile.Effort)} · scope {Describe(profile.Scope)}"));
            var task = new TextBox { AcceptsReturn=true, TextWrapping=TextWrapping.Wrap, Height=62,
                VerticalScrollBarVisibility=ScrollBarVisibility.Auto, MaxLength=2000, Margin=new Thickness(0,0,0,9),
                Text=existing?.Tasks?.GetValueOrDefault(profile.Id) ?? "", ToolTip="Optional task for this turn. Blank uses the template and prompt." };
            AutomationProperties.SetName(task,$"Task for {profile.Name}");
            tasks.Add(profile.Id,task);
            content.Children.Add(task);
        }
        var form = new StackPanel { Children = {
            Label($"{CodexPaths.ProfileName} · {chat.Name} · {access}\n{project ?? "No project"}"),
            Label("Delegation may use additional model allowance. Assignments are requests within current permissions. You can review the complete message before sending."),
            new WrapPanel { Children = { Label("Max concurrent subagents   "), parallel } },
            new ScrollViewer { MaxHeight=Math.Clamp(ActualHeight - 380,100,345),
                VerticalScrollBarVisibility=ScrollBarVisibility.Auto,Content=content }
        }};
        if (LocalDialog("Assign tasks for one turn","Add to draft",form).ShowDialog()!=true) return false;
        if (_viewModel.SelectedSession?.Id != chat.Id || _viewModel.ProjectDirectory != project || _viewModel.AccessMode != access)
        { _viewModel.ReportStatus("Recipient or scope changed. Review the assignment again."); return false; }
        var plan = new AgentPlan(profiles.ToArray(),tasks.ToDictionary(x=>x.Key,x=>x.Value.Text.Trim()),parallel.SelectedItem is int n ? n : 1);
        if (Operations.AgentInstructions(plan.Profiles,plan).Length > 15500)
        { _viewModel.ReportStatus("The assignment is too long. Shorten the tasks or choose fewer profiles."); return false; }
        _viewModel.SetAgentPlan(chat.Id,plan);
        UpdateAttachmentsLabel();
        UpdateDraftPreview();
        ShowTool(ConversationTab);
        _viewModel.ReportStatus($"{profiles.Count} profile(s) staged for {chat.Name} · maximum {plan.RequestedConcurrency} concurrent · no submission yet");
        return true;
    }

    private async Task<string> ReadAgentEvidenceAsync(string id,CancellationToken token)
    {
        var parent = _viewModel.SelectedSession?.Id;
        var row = _viewModel.ChildAgentActivity.FirstOrDefault(x => x.Session.Id == id);
        if (row is null || row.Session.ParentThreadId is not { } thread || !_viewModel.IsSelectedAgent(id))
            return "Child is outside the selected chat.";
        var (events,usage) = await _viewModel.InspectChildAsync(row.Session,token);
        token.ThrowIfCancellationRequested();
        if (parent != _viewModel.SelectedSession?.Id || !_viewModel.IsSelectedAgent(id) || !_viewModel.ChildAgents.Any(x => x.Id == id && x.ParentThreadId == thread && x.LogPath == row.Session.LogPath))
            return "Chat changed. Choose a child in the active chat.";
        var evidence = events.Where(x => x.SessionId == id).OrderByDescending(x=>x.Timestamp).ToArray();
        string Label(string kind) => evidence.FirstOrDefault(x => x.Kind == kind)?.Detail is { } text
            ? Operations.Safe(text,480) : "unavailable";
        var tools = Operations.Project(evidence,new HashSet<string> {id});
        var failures = tools.Count(x => x.NeedsAttention);
        if (usage?.SessionId != id) usage = null;
        string Tokens(long? value) => value?.ToString("N0") ?? "unknown";
        var totals = $"Reported tokens · input {Tokens(usage?.InputTokens)} · output {Tokens(usage?.OutputTokens)} · cached input {Tokens(usage?.CachedInputTokens)}";
        return $"{thread} → {id} · {row.Status}\nLast recorded {row.Session.LastActivityAt.LocalDateTime:g}\n" +
            $"Recorded settings · {Label("TurnSettings")}\nContext · {Operations.Budget(usage)}\n{totals}\n" +
            $"Latest request · {Label("UserMessage")}\nLatest response · {Label("AgentMessage")}\n" +
            $"{failures} attention events in {evidence.Length} loaded records\n" +
            string.Join("\n",tools.Take(20).Select(x => $"  └─ {x}"));
    }
}
