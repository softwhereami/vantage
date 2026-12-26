using CodexControlCenter.Core;

namespace CodexControlCenter.Tests;

public sealed class AgentProfileTests
{
    [Fact]
    public void ProfilesRoundTripAndCorruptStoreIsPreserved()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "profiles.json");
            var store = new AgentProfileStore(path);
            var profile = new AgentProfile { Name = "Reviewer", Resources = new() { ["docs"] = ResourcePolicy.Once } };
            store.Save(new[] { profile });
            var restored = Assert.Single(store.Load());
            Assert.Equal(profile.Id, restored.Id);
            Assert.Equal(ResourcePolicy.Once, restored.Resources["docs"]);
            File.WriteAllText(path, "{broken");
            Assert.Empty(store.Load());
            Assert.NotNull(store.LoadError);
            Assert.Throws<IOException>(() => store.Save(Array.Empty<AgentProfile>()));
            Assert.Equal("{broken", File.ReadAllText(path));
        }
        finally { dir.Delete(true); }
    }
}
