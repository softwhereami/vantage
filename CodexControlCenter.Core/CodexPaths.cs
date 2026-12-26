namespace CodexControlCenter.Core;

public static class CodexPaths
{
    public static bool IsSecondaryProfile { get; private set; }
    public static string? PrimaryHomeOverride { get; private set; }
    public static string ProfileName => IsSecondaryProfile ? "Account 2" : "Account 1";

    public static string Home
    {
        get
        {
            var configured = Environment.GetEnvironmentVariable("CODEX_HOME");
            return !string.IsNullOrWhiteSpace(configured)
                ? Path.GetFullPath(configured)
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
        }
    }

    private static string AppDataRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "CodexControlCenter");

    public static string AppData => AppDataFor(IsSecondaryProfile);

    public static string AppDataFor(bool secondary) => secondary ? Path.Combine(AppDataRoot, "Account2") : AppDataRoot;

    public static void UseSecondaryProfile()
    {
        if (IsSecondaryProfile) return;
        var secondaryHome = Path.Combine(AppDataRoot, "Account2", "CodexHome");
        if (string.Equals(Path.TrimEndingDirectorySeparator(Home), secondaryHome, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The primary Codex home already points to Account 2.");
        Directory.CreateDirectory(secondaryHome);
        PrimaryHomeOverride = Environment.GetEnvironmentVariable("CODEX_HOME");
        Environment.SetEnvironmentVariable("CODEX_HOME", secondaryHome);
        IsSecondaryProfile = true;
    }
}
