using System.Text.Json;
using System.Text;
using CodexControlCenter.Core;

namespace CodexControlCenter.Tests;

public sealed class CodexAccountAndFailureTests
{
    [Theory]
    [InlineData("https://auth.openai.com/oauth/authorize?state=example", true)]
    [InlineData("https://auth0.openai.com/authorize", true)]
    [InlineData("https://auth.openai.com.example/authorize", false)]
    [InlineData("http://auth.openai.com/oauth/authorize", false)]
    [InlineData("https://example@auth.openai.com/oauth/authorize", false)]
    public void LoginOpensOnlyTrustedHttpsDestinations(string address, bool trusted) =>
        Assert.Equal(trusted, CodexAppServerConnection.TryGetChatGptLoginUrl(address, out _));

    [Fact]
    public void AppServerPipesDecodeUtf8IndependentlyOfTheWindowsCodePage()
    {
        var start = CodexAppServerConnection.CreateStartInfo("codex");
        var text = "It’s ready — résumé.";
        var bytes = Encoding.UTF8.GetBytes(text);
        Assert.Equal(text, start.StandardOutputEncoding!.GetString(bytes));
        Assert.Equal(bytes, start.StandardInputEncoding!.GetBytes(text));
        Assert.Empty(start.StandardInputEncoding.GetPreamble());
    }

    [Fact]
    public void TurnFailureShowsTheReasonWithoutDisclosingCredentials()
    {
        using var input = JsonDocument.Parse("""
            {"error":{"message":"This model is unavailable on your plan.","codexErrorInfo":"modelNotFound",
              "additionalDetails":"API key=secret-test-credential"}}
            """);
        var failure = Assert.IsType<CodexTurnFailure>(CodexTurnFailure.Read(input.RootElement));
        Assert.Contains("unavailable on your plan", failure.Reason);
        Assert.DoesNotContain("secret-test-credential", failure.Reason);
        Assert.False(failure.SignInRequired);
    }

    [Theory]
    [InlineData("""{"error":{"codexErrorInfo":"unauthorized"}}""", true)]
    [InlineData("""{"error":{"codexErrorInfo":{"responseStreamConnectionFailed":{"httpStatusCode":401}}}}""", true)]
    [InlineData("""{"error":{"codexErrorInfo":"usageLimitExceeded"}}""", false)]
    public void DistinguishesAuthenticationFromOtherFailures(string json, bool signIn)
    {
        using var input = JsonDocument.Parse(json);
        var failure = Assert.IsType<CodexTurnFailure>(CodexTurnFailure.Read(input.RootElement));
        Assert.Equal(signIn, failure.SignInRequired);
        Assert.NotEmpty(failure.Reason);
    }
}
