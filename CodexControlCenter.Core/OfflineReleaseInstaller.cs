using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;

namespace CodexControlCenter.Core;

// The caller supplies a separately trusted key. A signed manifest authenticates the
// whole archive, including paths, before anything is staged.
public sealed class OfflineReleaseInstaller(ReleaseTrust trust)
{
    private const long MaxExpanded = 3L * 1024 * 1024 * 1024;
    public sealed record Result(string Version, string BackupPath);
    public ReleaseTrust.Manifest Review(byte[] manifest, byte[] signature, DateTimeOffset now) =>
        trust.Verify(manifest,signature,now) ?? throw new InvalidDataException("Manifest is not trusted or expired.");

    public Result Install(string installDirectory, string archivePath, byte[] manifest, byte[] signature,
        bool rollback, DateTimeOffset now)
    {
        var root = Path.GetFullPath(installDirectory);
        var parent = Directory.GetParent(root)?.FullName ?? throw new InvalidDataException("Installation folder has no parent.");
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException("Installation folder is missing.");
        AssertNoLinks(root);
        var currentPath = Path.Combine(root,"CodexControlCenter.App.exe");
        var current = VersionOf(currentPath);
        var info = trust.Verify(manifest,signature,now) ?? throw new InvalidDataException("Manifest is not trusted or expired.");
        var next = new Version(info.Version);
        if (rollback ? next >= current : next <= current)
            throw new InvalidDataException(rollback ? "Rollback requires an older signed release." : "Update requires a newer signed release.");

        using var package = new FileStream(archivePath,FileMode.Open,FileAccess.Read,FileShare.Read);
        if (package.Length != info.Size ||
            !CryptographicOperations.FixedTimeEquals(SHA256.HashData(package),Convert.FromHexString(info.Sha256)))
            throw new InvalidDataException("Archive does not match its signed manifest.");
        package.Position = 0;
        var stage = Path.Combine(parent,".vantage-stage-"+Guid.NewGuid().ToString("N"));
        var backup = Path.Combine(parent,".vantage-backup-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stage);
        try
        {
            using (var zip = new ZipArchive(package,ZipArchiveMode.Read,leaveOpen:true))
            {
                if (zip.Entries.Count is 0 or > 20000) throw new InvalidDataException("Archive entry count is invalid.");
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                long total = 0;
                foreach (var entry in zip.Entries)
                {
                    var name = entry.FullName;
                    if (name.Length is 0 or > 512 || name.Contains('\\') || name.Contains(':') ||
                        name.StartsWith('/') || name.Split('/').Any(part => part is "" or "." or "..") ||
                        ((entry.ExternalAttributes >> 16) & 0xF000) == 0xA000)
                        throw new InvalidDataException("Archive contains an unsupported path.");
                    if (!seen.Add(name)) throw new InvalidDataException("Archive contains duplicate paths.");
                    total = checked(total + entry.Length);
                    if (total > MaxExpanded || entry.Length > 1024L * 1024 * 1024)
                        throw new InvalidDataException("Archive exceeds the expanded size limit.");
                    var destination = Path.GetFullPath(Path.Combine(stage,name.Replace('/',Path.DirectorySeparatorChar)));
                    if (!destination.StartsWith(stage + Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("Archive escapes the staging folder.");
                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    using var source = entry.Open();
                    using var target = new FileStream(destination,FileMode.CreateNew,FileAccess.Write,FileShare.None);
                    source.CopyTo(target);
                    if (target.Length != entry.Length) throw new InvalidDataException("Archive entry changed during extraction.");
                }
            }
            foreach (var name in new[] {"CodexControlCenter.App.exe","CodexControlCenter.App.dll","CodexControlCenter.Core.dll",
                     "CodexControlCenter.App.deps.json","CodexControlCenter.App.runtimeconfig.json","EditorWeb/index.html","EditorWeb/editor.js"})
                if (!File.Exists(Path.Combine(stage,name))) throw new InvalidDataException("Archive is missing required application files.");
            if (VersionOf(Path.Combine(stage,"CodexControlCenter.App.exe")) != next ||
                VersionOf(Path.Combine(stage,"CodexControlCenter.App.dll")) != next)
                throw new InvalidDataException("Application version does not match the signed manifest.");
            // Preserve the existing local uninstaller when the signed portable ZIP
            // does not include one. It is never executed as part of the update.
            var uninstaller = Path.Combine(root,"uninstall.ps1");
            if (File.Exists(uninstaller) && !File.Exists(Path.Combine(stage,"uninstall.ps1")))
            {
                if ((File.GetAttributes(uninstaller) & FileAttributes.ReparsePoint) != 0 ||
                    new FileInfo(uninstaller).Length > 1024 * 1024)
                    throw new InvalidDataException("Local uninstaller cannot be preserved safely.");
                File.Copy(uninstaller,Path.Combine(stage,"uninstall.ps1"));
            }
            AssertNoLinks(root);
            AssertClosed(currentPath);
            if (VersionOf(currentPath) != current) throw new IOException("Installation changed during review.");
            Directory.Move(root,backup);
            try { Directory.Move(stage,root); }
            catch { if (!Directory.Exists(root)) Directory.Move(backup,root); throw; }
            return new(info.Version,backup);
        }
        finally
        {
            if (Directory.Exists(stage)) Directory.Delete(stage,true);
        }
    }

    private static Version VersionOf(string file)
    {
        var value = FileVersionInfo.GetVersionInfo(file).ProductVersion?.Split('+')[0];
        if (!Version.TryParse(value,out var version) || version.Build < 0) throw new InvalidDataException("Application version is unavailable.");
        return new Version(version.Major,version.Minor,version.Build);
    }

    private static void AssertNoLinks(string path)
    {
        for (var item = new DirectoryInfo(path); item is not null; item = item.Parent)
            if ((item.Attributes & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("Linked installation path is unsupported.");
    }

    private static void AssertClosed(string executable)
    {
        foreach (var process in Process.GetProcessesByName("CodexControlCenter.App"))
        using (process)
        {
            try
            {
                if (string.Equals(process.MainModule?.FileName,executable,StringComparison.OrdinalIgnoreCase))
                    throw new IOException("Exit the installed application before replacing it.");
            }
            catch (System.ComponentModel.Win32Exception) { throw new IOException("Cannot verify whether the installed application is running."); }
            catch (InvalidOperationException) { }
        }
    }
}
