using CodexControlCenter.Core;

namespace CodexControlCenter.Tests;

public sealed class AgentLineageTests
{
    private static SessionInfo Child(string id,string parent) =>
        new(id,id,"","","",default,default,false,parent,AgentNickname:"same",AgentPath:"same",IsSubagent:true);

    [Fact]
    public void OnlyUniqueChainsReachTheSelectedChatOrItsContinuation()
    {
        var sessions = new[] { Child("leaf","branch"),Child("branch","continued"),Child("direct","root"),
            Child("sibling","other"),Child("lost","missing"),Child("duplicate","other"),Child("duplicate","root"),
            Child("ambiguous","duplicate"),Child("cycle1","cycle2"),Child("cycle2","cycle1"),
            Child("imposter","root") with { IsSubagent=false },Child("root","branch") };
        var visible = AgentLineage.Descendants(sessions,["root","continued"]).Select(x=>x.Id).ToArray();
        Assert.Equal(3,visible.Length);
        Assert.Contains("direct",visible);
        Assert.Contains("branch",visible);
        Assert.Equal("leaf",visible.Last());
        Assert.Equal("sibling",Assert.Single(AgentLineage.Descendants(sessions,["other"])).Id);
    }

    [Fact]
    public void DeepUnorderedHistoryIsTraversedWithoutRecursion()
    {
        var sessions = Enumerable.Range(1,1000).Select(i => Child(i.ToString(),(i-1).ToString())).Reverse();
        var agents = AgentLineage.Descendants(sessions,["0"]);
        Assert.Equal(1000,agents.Count);
        Assert.Equal("1000",agents.Last().Id);
    }
}
