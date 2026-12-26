using System.Text.Json;
using CodexControlCenter.Core;

namespace CodexControlCenter.Tests;

public sealed class AccountUsageTests
{
    [Fact]
    public void ParsesAccountWideWindowsByReportedDuration()
    {
        using var json = JsonDocument.Parse("""
            {"rateLimits":{"planType":"plus","primary":null,"secondary":null},
             "rateLimitsByLimitId":{"codex":{"planType":"plus",
               "primary":{"usedPercent":32,"windowDurationMins":300,"resetsAt":1797426000},
               "secondary":{"usedPercent":71,"windowDurationMins":10080,"resetsAt":1798030800}}}}
            """);
        var parsed = CodexAccountUsageReader.Parse(json.RootElement, DateTimeOffset.UnixEpoch);
        Assert.Equal("plus", parsed.Plan);
        Assert.Equal(32, parsed.FiveHour?.UsedPercent);
        Assert.Equal(71, parsed.Weekly?.UsedPercent);
    }

    [Fact]
    [Trait("Category", "LocalSmoke")]
    public async Task InstalledAppServerCanReadAccountLimitsWhenRequested()
    {
        if (Environment.GetEnvironmentVariable("CODEX_CONTROL_CENTER_ACCOUNT_SMOKE") != "1") return;
        var usage = await new CodexAccountUsageReader().ReadAsync();
        Assert.NotNull(usage.Source);
    }

    [Fact]
    [Trait("Category", "LocalSmoke")]
    public async Task InteractiveAdapterCanInitializeWithoutStartingATurnWhenRequested()
    {
        if (Environment.GetEnvironmentVariable("CODEX_CONTROL_CENTER_CONTROL_SMOKE") != "1") return;
        await using var connection = await CodexAppServerConnection.StartAsync();
        Assert.NotNull(connection);
    }
}
