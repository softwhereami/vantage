using CodexControlCenter.Core;

namespace CodexControlCenter.Tests;

public sealed class VaultGitHubIsolationTests
{
    [Fact]
    public void SeparateSourceControlCommandDoesNotChangeVaultEnvironment()
    {
        var source = new System.Diagnostics.ProcessStartInfo();
        source.Environment.Clear();
        source.Environment["GH_TOKEN"] = "inherited";
        source.Environment["GH_CONFIG_DIR"] = "personal";
        source.Environment["GITHUB_TOKEN"] = "inherited";
        var vault = new Dictionary<string,string?>(source.Environment);
        GitHubVaultStore.ConfigureEnvironment(vault,"vault",background:true);
        GitHubRepositoryReader.SetInteractiveProfile(source,"source-control");
        Assert.Equal("source-control",source.Environment["GH_CONFIG_DIR"]);
        Assert.False(source.Environment.ContainsKey("GH_TOKEN"));
        Assert.False(source.Environment.ContainsKey("GITHUB_TOKEN"));
        Assert.False(source.Environment.ContainsKey("GH_PROMPT_DISABLED"));
        Assert.Equal("vault",vault["GH_CONFIG_DIR"]);
        Assert.Equal("1",vault["GH_PROMPT_DISABLED"]);
        Assert.False(source.UseShellExecute);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void VaultCommandsUseOnlyTheirOwnGitHubCredentials(bool background)
    {
        var environment = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["GH_CONFIG_DIR"] = "other-config", ["GH_TOKEN"] = "token", ["GITHUB_TOKEN"] = "token",
            ["GH_ENTERPRISE_TOKEN"] = "token", ["GITHUB_ENTERPRISE_TOKEN"] = "token",
            ["GH_REPO"] = "owner/repo", ["GH_HOST"] = "example.invalid", ["GH_PROMPT_DISABLED"] = "1",
            ["UNRELATED_SETTING"] = "keep"
        };

        GitHubVaultStore.ConfigureEnvironment(environment, "vault-config", background);

        Assert.Equal("vault-config", environment["GH_CONFIG_DIR"]);
        foreach (var key in new[] { "GH_TOKEN", "GITHUB_TOKEN", "GH_ENTERPRISE_TOKEN", "GITHUB_ENTERPRISE_TOKEN", "GH_REPO", "GH_HOST" })
            Assert.False(environment.ContainsKey(key), key);
        Assert.Equal("keep", environment["UNRELATED_SETTING"]);
        if (background) Assert.Equal("1", environment["GH_PROMPT_DISABLED"]);
        else Assert.False(environment.ContainsKey("GH_PROMPT_DISABLED"));
    }
}
