using System.Text.Json;
using CodexControlCenter.Core;

namespace CodexControlCenter.Tests;

public class UserInputTests
{
    private static AppServerRequest Request(string body) => new(JsonDocument.Parse("17").RootElement.Clone(), "item/tool/requestUserInput", JsonDocument.Parse(body).RootElement.Clone());

    [Fact]
    public void ParsesQuestionsAndCreatesProtocolResponseWithOriginalIds()
    {
        var request = Request("""{"threadId":"thread-a","isBlocking":true,"questions":[{"id":"choice","header":"Choice","question":"Which?","options":[{"label":"One","description":"First"}],"isOther":true},{"id":"secret","header":"Secret","question":"Value?","isSecret":true,"options":null}]}""");
        Assert.True(UserInputRequest.TryParse(request, out var form));
        Assert.True(form!.IsBlocking);
        Assert.True(form.Questions[1].IsSecret);
        var response = JsonSerializer.SerializeToElement(form.Response(new Dictionary<string, string> { ["choice"] = "One", ["secret"] = "private" }));
        Assert.Equal("One", response.GetProperty("answers").GetProperty("choice").GetProperty("answers")[0].GetString());
        Assert.Equal("private", response.GetProperty("answers").GetProperty("secret").GetProperty("answers")[0].GetString());
    }

    [Fact]
    public void RejectsIncompleteDuplicateAndUnlistedAnswers()
    {
        var duplicate = Request("""{"threadId":"t","isBlocking":true,"questions":[{"id":"q","header":"h","question":"?"},{"id":"q","header":"h","question":"?"}]}""");
        Assert.False(UserInputRequest.TryParse(duplicate, out _));
        var request = Request("""{"threadId":"t","isBlocking":true,"questions":[{"id":"q","header":"h","question":"?","options":[{"label":"A","description":"a"}]}]}""");
        Assert.True(UserInputRequest.TryParse(request, out var form));
        Assert.Throws<ArgumentException>(() => form!.Response(new Dictionary<string, string>()));
        Assert.Throws<ArgumentException>(() => form!.Response(new Dictionary<string, string> { ["q"] = "B" }));
    }
}
