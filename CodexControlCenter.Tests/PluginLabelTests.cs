using System.Text.Json;
using CodexControlCenter.Core;

namespace CodexControlCenter.Tests;

public sealed class PluginLabelTests
{
    [Theory]
    [InlineData("""{"id":"sample@market","name":"sample","interface":{"displayName":"Sample Tools"}}""", "Sample Tools")]
    [InlineData("""{"id":"sample@market","name":"sample","interface":{"displayName":"  "}}""", "sample")]
    [InlineData("""{"id":"sample@market","name":"","interface":null}""", "sample")]
    public void UsesAdvertisedLabelWithFallbacks(string json, string expected)
    {
        using var document = JsonDocument.Parse(json);
        Assert.Equal(expected, CodexAppServerConnection.PluginLabel(document.RootElement));
    }
}
