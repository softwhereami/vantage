using System.Text;
using CodexControlCenter.Core;

namespace CodexControlCenter.Tests;

public sealed class TerminalSmokeTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "LocalSmoke")]
    public async Task WindowsPseudoConsoleRunsLocalCommandWhenRequested(bool powerShell)
    {
        if (!OperatingSystem.IsWindows()
            || Environment.GetEnvironmentVariable("CODEX_CONTROL_CENTER_TERMINAL_SMOKE") != "1") return;
        using var terminal = new PseudoConsoleHost();
        const string expected = "ccc_terminal_24690";
        var observed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exited = new TaskCompletionSource<int?>(TaskCreationOptions.RunContinuationsAsynchronously);
        terminal.Ended += code => exited.TrySetResult(code);
        var output = new StringBuilder();
        terminal.Output += value =>
        {
            output.Append(value);
            if (output.ToString().Contains(expected, StringComparison.Ordinal))
                observed.TrySetResult();
        };
        var shell = powerShell ? @"WindowsPowerShell\v1.0\powershell.exe" : "cmd.exe";
        var options = powerShell ? PseudoConsoleHost.WindowsPowerShellOptions : "/d /q";
        var command = powerShell ? "Write-Output ('ccc_terminal_' + (12345*2))\r" : "set /a n=12345*2\recho ccc_terminal_%n%\r";
        terminal.Start(Path.Combine(Environment.SystemDirectory, shell), Path.GetTempPath(), 100, 35, options);
        Assert.True(terminal.Send(command));
        var completed = await Task.WhenAny(observed.Task, exited.Task, Task.Delay(5000));
        Assert.DoesNotContain("LinkID=135170", output.ToString());
        var code = exited.Task.IsCompleted ? await exited.Task : null;
        Assert.True(completed == observed.Task, $"Shell exit code: 0x{code:X8}. ConPTY output: " + JsonEscape(output.ToString()));
    }

    private static string JsonEscape(string value) =>
        System.Text.Json.JsonSerializer.Serialize(value.Length > 1000 ? value[^1000..] : value);
}
