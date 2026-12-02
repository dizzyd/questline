using System.IO;
using System.Linq;
using System.Threading.Tasks;
using questline;
using questline.Server;
using Vintagestory.API.Common;
using VsTestkit.Testing;
using static VsTestkit.Testing.Vs;

namespace Questline.Tests
{
    /// <summary>
    /// The pack checker finds what the server finds. The qltest fixture is checked twice: by the
    /// server as it loaded, and the checker's way, from a snapshot of this game and the fixture's
    /// files on disk. The snapshot is saved, so the command-line checker can be run against it too.
    /// </summary>
    [SingleplayerOnly]
    public class PackCheckTests
    {
        static QuestEngine Engine => Sapi.ModLoader.GetModSystem<QuestlineModSystem>().Engine;

        [VsTest(TimeoutMs = 120000)]
        public async Task TheCheckerFindsWhatTheServerFinds()
        {
            await OnServer();
            var fixture = Sapi.ModLoader.GetMod("qltest");
            if (fixture == null) Skip("the qltest fixture isn't loaded; pass --mods tests/fixtures/Mods");

            // Through JSON and back, as the command-line checker reads it.
            var snapshot = GameSnapshot.FromJson(Engine.Snapshot().ToJson());
            string file = Path.Combine(Sapi.GetOrCreateDataPath("ModConfig"), "questline", "questline-snapshot.json");
            Directory.CreateDirectory(Path.GetDirectoryName(file));
            File.WriteAllText(file, Engine.Snapshot().ToJson());
            Log($"snapshot: {new FileInfo(file).Length / 1024} KB at {file}; fixture at {fixture.SourcePath}");

            var (registry, problems) = new PackFacts(snapshot, [fixture.SourcePath]).Check(Sapi.Logger);
            var checker = problems.Where(p => p.StartsWith("qltest:")).OrderBy(p => p).ToList();
            await Until(() => Engine.GraphChecksDone, 1200, "the graph checks, built in the background");
            var server = Engine.Problems.Where(p => p.StartsWith("qltest:")).OrderBy(p => p).ToList();

            foreach (var p in checker.Except(server)) Log("checker only: " + p);
            foreach (var p in server.Except(checker)) Log("server only: " + p);
            Assert.Equal(server.Count, checker.Count, "as many problems");
            Assert.True(checker.SequenceEqual(server), "the same problems");
            Assert.Equal(Engine.Registry.Quests.Keys.Count(k => k.StartsWith("qltest:")), registry.Quests.Count, "the same quests load");
        }

        /// <summary>
        /// examples/addon-mod, the addon the README points other mods' authors at, checks clean
        /// beside Questline's own chapters: it adds its quest to a base chapter and its copy of
        /// fire-pot replaces Questline's.
        /// </summary>
        [VsTest(TimeoutMs = 120000)]
        public async Task TheExampleAddonChecksClean()
        {
            await OnServer();
            var fixture = Sapi.ModLoader.GetMod("qltest");
            if (fixture == null) Skip("the qltest fixture isn't loaded; pass --mods tests/fixtures/Mods");

            // The fixture sits in the repo at tests/fixtures/Mods/qltest, and the example beside tests/.
            var repo = new DirectoryInfo(fixture.SourcePath);
            while (repo != null && !Directory.Exists(Path.Combine(repo.FullName, "examples", "addon-mod"))) repo = repo.Parent;
            if (repo == null) Skip($"no examples/addon-mod above {fixture.SourcePath}");

            var snapshot = GameSnapshot.FromJson(Engine.Snapshot().ToJson());
            var (registry, problems) = new PackFacts(snapshot,
                [Path.Combine(repo.FullName, "questline"), Path.Combine(repo.FullName, "examples", "addon-mod")]).Check(Sapi.Logger);

            foreach (var p in problems) Log("problem: " + p);
            Assert.Equal(0, problems.Count, "problems");
            Assert.True(registry.Get("examplemod:cast-pot") != null, "the example's own quest loads");
            Assert.Equal("questline:clay-and-fire", registry.ChaptersById.Values.First(c => c.Quests.Any(q => q.Id == "examplemod:cast-pot")).Id, "in the chapter it extends");
            Assert.True(registry.Get("questline:fire-pot")?.Page.Any(b => b.Lang == "examplemod:fire-pot-examplemod") == true, "its fire-pot replaces Questline's");
        }
    }
}
