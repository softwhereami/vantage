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

    private const string ParentHome = "VANTAGE_PRIMARY_HOME";
    private static string SecondaryHome => Path.Combine(AppDataRoot,"Account2","CodexHome");

    public static void ConfigureOtherAccount(System.Diagnostics.ProcessStartInfo info)
    {
        if (IsSecondaryProfile)
        {
            info.Environment.Remove(ParentHome);
            if(PrimaryHomeOverride is { Length:>0 } home) info.Environment["CODEX_HOME"]=home;
            else info.Environment.Remove("CODEX_HOME");
            return;
        }
        if (string.Equals(Path.TrimEndingDirectorySeparator(Home), SecondaryHome, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The primary Codex home already points to Account 2.");
        info.ArgumentList.Add("--account-2");
        info.Environment[ParentHome]=Home;
        info.Environment["CODEX_HOME"]=SecondaryHome;
    }

    public static bool UseSecondaryProfile()
    {
        if (IsSecondaryProfile) return true;
        if (!string.Equals(Path.TrimEndingDirectorySeparator(Home),SecondaryHome,StringComparison.OrdinalIgnoreCase)) return false;
        var original=Environment.GetEnvironmentVariable(ParentHome);
        if(string.IsNullOrWhiteSpace(original) || !Path.IsPathFullyQualified(original) ||
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(original)).Equals(SecondaryHome,StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Account 2 requires a separate primary home.");
        Directory.CreateDirectory(SecondaryHome);
        PrimaryHomeOverride = original;
        IsSecondaryProfile = true;
        return true;
    }
}
