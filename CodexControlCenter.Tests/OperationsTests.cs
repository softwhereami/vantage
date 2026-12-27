using CodexControlCenter.Core;
using Xunit;

namespace CodexControlCenter.Tests;

public class OperationsTests
{
    [Fact]
    public void ManualHandoffMatchesAnExistingTaskOnly()
    {
        var id = Guid.NewGuid().ToString("N");
        var payload = $"REPLY {id}\r\nstatus password=example";
        Assert.False(ManualReply.TryMatch(payload,[],out _,out _));
        Assert.False(ManualReply.TryMatch("hello",["Task " + id],out _,out _));
        Assert.True(ManualReply.TryMatch(payload,["Task " + id],out var match,out var body));
        Assert.Equal(id,match);
        Assert.DoesNotContain("example",body);
    }

    [Fact]
    public async Task ExitCodesSurviveIndexSearchReviewAndRestartWithinASession()
    {
        using var store = new EventStore("unused",sessionOnly:true);
        await store.InitializeAsync();
        var item = new ActivityEvent("test","a","Test","failure","example",DateTimeOffset.Now,null) { ExitCode = 12 };
        await store.RecordLocalAsync(item,default);
        Assert.Equal(12,(await store.SearchAsync("example")).Single().ExitCode);
        Assert.True(Operations.NeedsAttention((await store.RecentAsync("a")).Single()));
        Assert.Empty(await store.RecentAsync("b"));
    }

    [Fact]
    public void ScopeBoundedAndRedacted()
    {
        var row = new ActivityEvent("a","one","McpToolCall","Tool x","password=hidden",DateTimeOffset.Now,"turn");
        var output = Operations.Project([row, row, row with { SessionId = "two", Id = "b" },
            row with { Kind = "AgentMessage", Id = "c" }, row with { Kind = "FileRead", Detail = "file.cs\nprivate body", Id = "d" },
            row with { Kind = "ContextReceipt", Id = "e" }], new HashSet<string>{"one"});
        Assert.Equal(new[]{"Tool","Observed","Submitted"}, output.Select(x => x.Group));
        Assert.DoesNotContain("hidden",output[0].Evidence);
        Assert.Equal("file.cs", output[1].Evidence);
        Assert.Equal(500, Operations.Project(Enumerable.Range(0,50000).Select(i => row with {Id=i.ToString()}), new HashSet<string>{"one"}).Count);
        Assert.Contains("unknown",Operations.Budget(null));
    }

    [Fact]
    public void ExecutionAndContextPreserveThreadBoundariesAndUnknowns()
    {
        var start = new ActivityEvent("start","a","task_started","Turn started","",DateTimeOffset.Now,"shared");
        var read = start with { Id="first",Kind="FileRead",Detail="code.cs\nsecret body" };
        var rows = Operations.Project([start, start with { Id="end", Kind="task_complete", Title="Turn completed",
            Timestamp=start.Timestamp.AddSeconds(9) },start with {SessionId="b"},start with {Id="unlinked",TurnId=null},
            read,read with {Id="second"},read with {SessionId="b"},read with {Id="submission",Kind="ContextReceipt",Detail="image.png"}],
            new HashSet<string>{"a","b"});
        var branches = Operations.Execution(rows).ToArray();
        Assert.Equal(3,branches.Length);
        Assert.Contains("Completed",branches[0].Record);
        Assert.Contains("unknown",branches[1].Record);
        Assert.Equal("Turn unknown",branches[2].Record);
        var summary = Operations.ContextSummary(rows);
        Assert.Contains("2× code.cs",summary);
        Assert.Contains("1 submission",summary);
        Assert.DoesNotContain("secret body",summary);
    }

    [Fact]
    public void TaskAssignmentsArePerProfileAndBoundConcurrencyWithoutEditingTemplates()
    {
        AgentProfile[] profiles = [new() {Name="First",Scope="a"},new() {Name="Second",Scope="b"}];
        var plan = new AgentPlan(profiles,new() { [profiles[1].Id]="Check files", [Guid.NewGuid()]="Another chat" },99);
        var payload = Operations.AgentInstructions(profiles,plan);
        Assert.Contains("at most 2 selected subagent(s) concurrently",payload);
        Assert.Contains("at most 1 selected subagent(s) concurrently",Operations.AgentInstructions(profiles));
        Assert.True(payload.IndexOf("Second",StringComparison.Ordinal) < payload.IndexOf("Check files",StringComparison.Ordinal));
        Assert.DoesNotContain("Another chat",payload);
        Assert.Empty(profiles[1].Persona);
    }

    [Fact]
    public void LinkedAssignmentsWaitForTheirPrerequisitesAndRejectStaleOrDuplicateTasks()
    {
        AgentProfile[] profiles = [new() { Name = "First" },new() { Name = "Second" }];
        var goal = new LocalPlanItem(Guid.NewGuid(),"Goal","Goal",null,"",false,[]);
        var prerequisite = new LocalPlanItem(Guid.NewGuid(),"Build","Task",goal.Id,"",false,[]);
        var task = new LocalPlanItem(Guid.NewGuid(),"Review","Task",goal.Id,"",false,[prerequisite.Id]);
        var plan = new AgentPlan(profiles,new(),1,new() { [profiles[0].Id] = task.Id });
        Assert.Contains("prerequisite",plan.AssignmentBlocker([goal,prerequisite,task]));
        Assert.Null(plan.AssignmentBlocker([goal,prerequisite with { Completed = true },task]));
        Assert.Contains("no longer",plan.AssignmentBlocker([goal,prerequisite]));
        Assert.Contains("already complete",plan.AssignmentBlocker([goal,prerequisite with { Completed = true },task with { Completed = true }]));
        Assert.NotNull((plan with { PlanItems = new() { [profiles[0].Id] = task.Id,[profiles[1].Id] = task.Id } })
            .AssignmentBlocker([goal,prerequisite,task]));
        Assert.Null((plan with { PlanItems = null }).AssignmentBlocker([]));
    }

    [Fact]
    public void NoDelegationByDefaultAndAllRequestedFieldsReachReview()
    {
        Assert.Empty(Operations.AgentInstructions([]));
        var prompt = Operations.AgentInstructions([new() { Name = "Check", Scope="src", Environment="test",
            Resources = new() { ["review"] = ResourcePolicy.Ask }, Effort="medium" }]);
        foreach (var value in new[]{"at most 1", "src","test","review · Ask","medium"}) Assert.Contains(value,prompt);
    }
}
