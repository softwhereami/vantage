using CodexControlCenter.Core;

namespace CodexControlCenter.Tests;

public class LocalTaskPlanTests
{
    [Fact]
    public void PersistsPerSessionAndBlocksUntilPrerequisiteCompleted()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".json");
        try
        {
            var store = new LocalTaskPlanStore(path);
            var goal = new LocalPlanItem(Guid.NewGuid(), "Goal", "Goal", null, "", false, []);
            var task = new LocalPlanItem(Guid.NewGuid(), "Task", "Task", goal.Id, "Alice", false, [goal.Id]);
            store.Save("one", [goal, task]);
            Assert.Empty(store.Load("two"));
            Assert.True(LocalTaskPlanStore.IsBlocked(task, store.Load("one")));
            store.Save("one", [goal with { Completed = true }, task]);
            Assert.False(LocalTaskPlanStore.IsBlocked(task, store.Load("one")));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void ProposalActionsAreIdempotentAndRemainScopedToTheirChat()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".json");
        try
        {
            var store = new LocalTaskPlanStore(path);
            var goal = Guid.NewGuid();
            var task = Guid.NewGuid();
            store.CreateItem("chat-a", goal, "Release", goalId: null);
            store.CreateItem("chat-a", task, "Check build", goal);
            store.CreateItem("chat-a", task, "Check build", goal);

            Assert.Throws<InvalidOperationException>(() => store.SetCompleted("chat-b", task, true));
            Assert.Throws<ArgumentException>(() => store.CreateItem("chat-b", task, "Check build", goal));
            Assert.Empty(store.Load("chat-b"));
            Assert.Equal(2, store.Load("chat-a").Count);
            Assert.True(store.SetCompleted("chat-a", task, true).Single(item => item.Id == task).Completed);
            Assert.False(store.SetCompleted("chat-a", task, false).Single(item => item.Id == task).Completed);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void RejectsCyclesMissingLinksAndCompletingBlockedItems()
    {
        var store = new LocalTaskPlanStore(Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".json"));
        var a = new LocalPlanItem(Guid.NewGuid(), "A", "Goal", null, "", false, []);
        var b = new LocalPlanItem(Guid.NewGuid(), "B", "Goal", null, "", false, [a.Id]);
        Assert.Throws<ArgumentException>(() => store.Save("s", [a with { DependsOn = [b.Id] }, b]));
        Assert.Throws<ArgumentException>(() => store.Save("s", [b]));
        Assert.Throws<ArgumentException>(() => store.Save("s", [a, b with { Completed = true }]));
        Assert.Throws<ArgumentException>(() => store.Save("s", [a with { DependsOn = [a.Id] }]));
    }
}
