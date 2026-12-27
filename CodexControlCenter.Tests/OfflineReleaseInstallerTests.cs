using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using CodexControlCenter.Core;

namespace CodexControlCenter.Tests;

public sealed class OfflineReleaseInstallerTests
{
    [Fact]
    public void SignedRollbackKeepsBackupAndRejectsTamperingAndTraversal()
    {
        var temp=Directory.CreateTempSubdirectory();
        try
        {
            var install=temp.CreateSubdirectory("app").FullName;
            var testBinary=typeof(OfflineReleaseInstallerTests).Assembly.Location;
            var appVersion=Version.Parse(FileVersionInfo.GetVersionInfo(testBinary).ProductVersion!.Split('+')[0]);
            var existing=Environment.ProcessPath!;
            var existingVersion=Version.Parse(FileVersionInfo.GetVersionInfo(existing).ProductVersion!.Split('+')[0]);
            Assert.True(existingVersion>appVersion);
            File.Copy(existing,Path.Combine(install,"CodexControlCenter.App.exe"));
            File.WriteAllText(Path.Combine(install,"keep.txt"),"previous install");
            File.WriteAllText(Path.Combine(install,"uninstall.ps1"),"original uninstaller");
            var zipPath=Path.Combine(temp.FullName,"package.zip");
            using var key=ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var installer=new OfflineReleaseInstaller(new ReleaseTrust(key.ExportSubjectPublicKeyInfo()));
            byte[] MakePackage(string name)
            {
                if(File.Exists(zipPath)) File.Delete(zipPath);
                using(var zip=ZipFile.Open(zipPath,ZipArchiveMode.Create))
                {
                    foreach(var file in new[]{"CodexControlCenter.App.exe","CodexControlCenter.App.dll",
                        "CodexControlCenter.Core.dll","CodexControlCenter.App.deps.json",
                        "CodexControlCenter.App.runtimeconfig.json","EditorWeb/index.html","EditorWeb/editor.js",name}.Distinct())
                    {
                        var entry=zip.CreateEntry(file);
                        using var stream=entry.Open();
                        var bytes=file is "CodexControlCenter.App.exe" or "CodexControlCenter.App.dll"
                            ? File.ReadAllBytes(testBinary) : "fixture"u8.ToArray();
                        stream.Write(bytes);
                    }
                }
                return File.ReadAllBytes(zipPath);
            }
            (byte[],byte[]) Sign(byte[] bytes)
            {
                var manifest=JsonSerializer.SerializeToUtf8Bytes(new ReleaseTrust.Manifest("Vantage",appVersion.ToString(3),
                    "win-x64",bytes.Length,Convert.ToHexString(SHA256.HashData(bytes)),DateTimeOffset.UtcNow.AddHours(1),"fixture"));
                return (manifest,key.SignData(manifest,HashAlgorithmName.SHA256));
            }

            var (manifest,signature)=Sign(MakePackage("../escape"));
            Assert.Throws<InvalidDataException>(()=>installer.Install(install,zipPath,manifest,signature,true,DateTimeOffset.UtcNow));
            Assert.False(File.Exists(Path.Combine(temp.FullName,"escape")));
            Assert.Equal("previous install",File.ReadAllText(Path.Combine(install,"keep.txt")));
            (manifest,signature)=Sign(MakePackage("valid.txt"));
            var altered=signature.ToArray(); altered[0]^=1;
            Assert.Throws<InvalidDataException>(()=>installer.Install(install,zipPath,manifest,altered,true,DateTimeOffset.UtcNow));
            Assert.Throws<InvalidDataException>(()=>installer.Install(install,zipPath,manifest,signature,false,DateTimeOffset.UtcNow));
            var result=installer.Install(install,zipPath,manifest,signature,true,DateTimeOffset.UtcNow);
            Assert.Equal(appVersion.ToString(3),result.Version);
            Assert.Equal("previous install",File.ReadAllText(Path.Combine(result.BackupPath,"keep.txt")));
            Assert.True(File.Exists(Path.Combine(install,"valid.txt")));
            Assert.Equal("original uninstaller",File.ReadAllText(Path.Combine(install,"uninstall.ps1")));
        }
        finally { temp.Delete(true); }
    }
}
