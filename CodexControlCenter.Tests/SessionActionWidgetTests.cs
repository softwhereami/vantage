using CodexControlCenter.Core;

namespace CodexControlCenter.Tests;

public class SessionActionWidgetTests
{
    [Fact]
    public void ParsesOnlyCompleteBoundedTopLevelFences()
    {
        const string message = """
            ````markdown
            ```control-center-widget
            {"version":1,"kind":"create-goal","title":"Example only"}
            ```
            ````

            ```control-center-widget
            {"version":1,"kind":"create-task","title":"Run smoke checks","target":"Release"}
            ```

            ```control-center-widget
            {"version":1,"kind":"create-goal","title":"Unfinished"}
            """;

        var proposal = Assert.Single(SessionActionWidget.ParseMessage(message)).Widget;
        Assert.Equal("create-task", proposal.Kind);
        Assert.Equal("Release", proposal.Target);
        var display = SessionActionWidget.DisplayMessage(message);
        Assert.DoesNotContain("Run smoke checks", display);
        Assert.Contains("Example only", display);
        Assert.Contains("Unfinished", display);
    }

    [Theory]
    [InlineData("""{"version":2,"kind":"create-goal","title":"Goal"}""")]
    [InlineData("""{"version":1,"kind":"create-goal","title":"Goal","command":"anything"}""")]
    [InlineData("""{"version":1,"kind":"create-goal","kind":"complete-item","title":"Goal"}""")]
    [InlineData("""{"version":1,"kind":"skill-policy","title":"Goal","target":"skill","policy":"global"}""")]
    [InlineData("""{"version":1,"kind":"question","title":"Goal","choices":["Yes","YES"]}""")]
    [InlineData("""{"version":1,"kind":"check-files","title":"Goal","paths":"file.txt"}""")]
    public void RejectsUnknownVersionsFieldsAndInvalidValues(string json) =>
        Assert.False(SessionActionWidget.TryParse(json, out _));

    [Theory]
    [InlineData("""{"version":1,"kind":"skill-policy","title":"Allow review skill","target":"skill","policy":"when-needed"}""")]
    [InlineData("""{"version":1,"kind":"complete-item","title":"Reopen release","target":"Release","policy":"reopen"}""")]
    [InlineData("""{"version":1,"kind":"measurement","title":"Artifact size","paths":["dist/report.pdf"]}""")]
    [InlineData("""{"version":1,"kind":"checklist","title":"Release","target":"event-1","choices":["Check the logs"]}""")]
    public void AcceptsScopedPolicyAndReviewVariants(string json) =>
        Assert.True(SessionActionWidget.TryParse(json, out _));
}
