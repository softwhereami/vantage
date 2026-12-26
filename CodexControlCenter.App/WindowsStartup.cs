using System;
using System.IO;
using Microsoft.Win32;

namespace CodexControlCenter.App;

public static class WindowsStartup
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "CodexControlCenter";

    public static bool CanRegister
    {
        get
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe) ||
                !string.Equals(Path.GetFileName(exe), "CodexControlCenter.App.exe", StringComparison.OrdinalIgnoreCase))
                return false;
            var path = exe.Replace('/', '\\');
            return !path.Contains(@"\bin\", StringComparison.OrdinalIgnoreCase)
                && !path.Contains(@"\obj\", StringComparison.OrdinalIgnoreCase);
        }
    }

    public static bool IsEnabled
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(ValueName) is string;
        }
    }

    // Call only after an explicit startup setting action or during installation.
    public static void SetEnabled(bool enabled)
    {
        if (enabled && !CanRegister)
            throw new InvalidOperationException("Startup requires a published executable outside the build directory.");
        using var key = Registry.CurrentUser.CreateSubKey(RunKey)
            ?? throw new IOException("Unable to open Windows startup settings.");
        if (enabled)
            key.SetValue(ValueName, $"\"{Environment.ProcessPath}\" --start-minimized", RegistryValueKind.String);
        else
            key.DeleteValue(ValueName, false);
    }
}
