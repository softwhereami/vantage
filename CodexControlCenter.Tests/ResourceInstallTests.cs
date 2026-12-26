using System.IO.Compression;
using CodexControlCenter.Core;

namespace CodexControlCenter.Tests;

public sealed class ResourceInstallTests
{
    [Fact]
    public async Task InstallsSkillContentsAndPreservesExistingInstallation()
    {
        var root = Directory.CreateTempSubdirectory("ccc-skill-tests-");
        try
        {
            var package = Path.Combine(root.FullName, "skill.zip");
            using (var zip = ZipFile.Open(package, ZipArchiveMode.Create))
            {
                using (var file = new StreamWriter(zip.CreateEntry("source/skill/SKILL.md").Open()))
                    file.Write("---\nname: local-verify\ndescription: Example\n---\n");
                using var helper = new StreamWriter(zip.CreateEntry("source/skill/helpers/text.txt").Open());
                helper.Write("contents");
            }
            var target = Path.Combine(root.FullName, "user");
            Assert.Equal("local-verify", Assert.Single(await SkillPackageInstaller.InstallToAsync(package, false, target)));
            var installed = Path.Combine(target, "local-verify", "helpers", "text.txt");
            Assert.Equal("contents", File.ReadAllText(installed));
            await Assert.ThrowsAsync<IOException>(() => SkillPackageInstaller.InstallToAsync(package, false, target));
            Assert.Equal("contents", File.ReadAllText(installed));
        }
        finally { root.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("../SKILL.md")]
    [InlineData("source/AUX.txt")]
    [InlineData("C:/SKILL.md")]
    public async Task RejectsUnsafeArchivePaths(string path)
    {
        var root = Directory.CreateTempSubdirectory("ccc-skill-tests-");
        try
        {
            var package = Path.Combine(root.FullName, "skill.zip");
            using (var zip = ZipFile.Open(package, ZipArchiveMode.Create))
            {
                using var file = new StreamWriter(zip.CreateEntry(path).Open());
                file.Write("---\nname: unsafe-test\n---\n");
            }
            var target = Path.Combine(root.FullName, "user");
            await Assert.ThrowsAsync<InvalidDataException>(() => SkillPackageInstaller.InstallToAsync(package, false, target));
            Assert.False(Directory.Exists(target));
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public async Task PackageReviewShowsIncludedFilesAndDecliningCreatesNoInstallation()
    {
        var root = Directory.CreateTempSubdirectory("vantage-review-");
        try
        {
            var package = root.CreateSubdirectory("source").FullName;
            File.WriteAllText(Path.Combine(package,"SKILL.md"),"---\nname: reviewed\n---\n");
            File.WriteAllText(Path.Combine(package,"helper.txt"),"abc");
            var target = Path.Combine(root.FullName,"user");
            bool reviewed = false;
            var names = await SkillPackageInstaller.InstallToAsync(package,false,target,info =>
            {
                reviewed = true;
                Assert.Equal(package,info.Source);
                Assert.Equal(target,info.Destination);
                Assert.Equal(2,info.Files.Count);
                var file = Assert.Single(info.Files,x => x.Path == "reviewed/helper.txt");
                Assert.Equal(3,file.Bytes);
                Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData("abc"u8)),file.Sha256);
                return false;
            });
            Assert.True(reviewed);
            Assert.Empty(names);
            Assert.False(Directory.Exists(target));
        }
        finally { root.Delete(recursive:true); }
    }

    [Fact]
    public async Task ChangingAnApprovedFileDuringReviewStopsTheInstallation()
    {
        var root = Directory.CreateTempSubdirectory("vantage-review-");
        try
        {
            var package = root.CreateSubdirectory("source").FullName;
            File.WriteAllText(Path.Combine(package,"SKILL.md"),"---\nname: reviewed\n---\n");
            var helper = Path.Combine(package,"helper.txt");
            File.WriteAllText(helper,"abc");
            var target = Path.Combine(root.FullName,"user");
            await Assert.ThrowsAsync<IOException>(() => SkillPackageInstaller.InstallToAsync(package,false,target,info =>
            {
                File.WriteAllText(helper,"def");
                return true;
            }));
            Assert.Empty(Directory.EnumerateFileSystemEntries(target));
        }
        finally { root.Delete(recursive:true); }
    }

    [Fact]
    public void VaultGitHubPathsAndGitChecksumsAreDeterministic()
    {
        Assert.Equal("example/private-vault", GitHubVaultStore.ParseRepository("https://github.com/example/private-vault.git"));
        Assert.Throws<InvalidDataException>(() => GitHubVaultStore.ParseRepository("https://example.net/example/private-vault"));
        Assert.Throws<InvalidDataException>(() => GitHubVaultStore.ParseRepository("https://github.com/example/private-vault/tree/main"));
        Assert.Equal("e69de29bb2d1d6434b8b29ae775ad8c2e48c5391", GitHubVaultStore.GitBlobSha([]));
        Assert.Equal("ce013625030ba8dba906f756967f9e9ca394464a", GitHubVaultStore.GitBlobSha("hello\n"u8.ToArray()));
    }

    [Fact]
    public void LinkedVaultMovesOnlyAnUnchangedVerifiedSnapshot()
    {
        var scratch = Directory.CreateTempSubdirectory("ccc-remote-vault-tests-");
        try
        {
            var directory = Path.Combine(scratch.FullName, "Vault");
            var vault = new VaultWorkspace(directory);
            var branch = vault.CreateBranch("", "Shared");
            var file = Path.Combine(directory, "Shared", "note.txt");
            File.WriteAllText(file, "Original");
            var link = new VaultGitHubLink("owner/private", "vault/snapshot/files", new string('a', 40),
                new string('b', 40), "Shared", true);
            using (var stale = vault.PrepareLocalExport(branch.RelativePath))
            {
                File.WriteAllText(file, "Changed during upload");
                Assert.Throws<IOException>(() => vault.KeepGitHubLinkOnly(stale, link));
                Assert.Equal("Changed during upload", File.ReadAllText(file));
            }
            using var verified = vault.PrepareLocalExport(branch.RelativePath);
            vault.KeepGitHubLinkOnly(verified, link);
            Assert.False(File.Exists(file));
            Assert.Equal(link, vault.Describe(branch.RelativePath).GitHubLink);
        }
        finally { scratch.Delete(recursive: true); }
    }
}
