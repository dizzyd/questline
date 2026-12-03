using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using questline;
using questline.Model;
using questline.Server;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.Server;
using Vintagestory.GameContent;
using VsTestkit.Testing;
using static VsTestkit.Testing.Vs;

namespace Questline.Tests
{
    /// <summary>
    /// Clayworks makes everything clay-formed wet, under its own codes, turns off the game's
    /// storage vessel, and fires dyed clay into its own items. Its addon chapters replace the
    /// default questline's clay quests with ones that take those. Needs the real mod: run
    /// tests/fixtures/fetch.sh and pass --mods tests/fixtures/Clayworks as well as the fixture Mods.
    /// </summary>
    [RequiresClient, SingleplayerOnly]
    public class ClayworksTests
    {
        static QuestEngine Engine => Sapi.ModLoader.GetModSystem<QuestlineModSystem>().Engine;
        static IServerPlayer Me => (IServerPlayer)Player.Me;

        /// <summary>The addon's chapter files, each with the base chapter it extends: (file, chapter, base).</summary>
        static (string File, JObject Chapter, JObject Base)[] Addon() => Sapi.Assets.GetMany("questline/chapters/", "questline")
            .Where(a => a.Name.StartsWith("clayworks-"))
            .Select(a =>
            {
                var chapter = JObject.Parse(a.ToText());
                var baseChapter = JObject.Parse(Sapi.Assets.Get(new AssetLocation("questline", $"questline/chapters/{chapter["extends"]}.json")).ToText());
                return (a.Name, chapter, baseChapter);
            })
            .ToArray();

        /// <summary>Its tasks all done: claimable, as every one of these has a reward.</summary>
        static bool Finished(string id) => Engine.StateOf(Me.PlayerUID, "questline:" + id) is QuestState.Claimable or QuestState.Done;

        [BeforeEach]
        public async Task StartFresh()
        {
            await OnServer();
            if (!Sapi.ModLoader.IsModEnabled("clayworks")) Skip("Clayworks isn't loaded; run tests/fixtures/fetch.sh and pass --mods tests/fixtures/Clayworks");
            foreach (string name in new[] { GlobalConstants.hotBarInvClassName, GlobalConstants.backpackInvClassName })
            {
                foreach (var slot in Me.InventoryManager.GetOwnInventory(name))
                {
                    if (slot.Itemstack == null) continue;
                    slot.Itemstack = null;
                    slot.MarkDirty();
                }
            }
            Engine.Reset(Me);
            await Ticks(2);
        }

        /// <summary>
        /// Every file loads, and every quest in it replaces the base one: the server holds the
        /// addon's targets. A file that fails to load is reported under its own id, not its quests'.
        /// </summary>
        [VsTest(TimeoutMs = 300000)]
        public async Task EveryReplacementLoadsCleanly()
        {
            var addon = Addon();
            Assert.Equal(6, addon.Length, "the addon's chapter files");
            var ids = new List<string>();
            foreach (var (file, chapter, _) in addon)
            {
                foreach (var quest in chapter["quests"])
                {
                    string id = "questline:" + quest["id"];
                    ids.Add(id);
                    var targets = quest["tasks"].Select(t => (string)(t["item"] ?? t["block"])).ToList();
                    Assert.True(Engine.Registry.Get(id)?.Tasks.Select(t => t.Target).SequenceEqual(targets) == true, $"{id} from {file}");
                }
            }

            await Until(() => Engine.GraphChecksDone, 1200, "the graph checks, built in the background");
            var problems = Engine.Problems.Where(p => p.StartsWith("questline:clayworks-") || ids.Any(id => p.StartsWith(id + ":"))).ToList();
            foreach (var p in problems) Log("problem: " + p);
            Assert.Equal(0, problems.Count, "problems with the addon");
        }

        /// <summary>
        /// A replacement is its base quest with other tasks, and sometimes a page: same place,
        /// prerequisites, rewards and shape. When the base quest changes, this says which copy to change too.
        /// </summary>
        [VsTest]
        public void ReplacementsDifferFromTheirBaseOnlyInTasksAndPage()
        {
            foreach (var (file, chapter, baseChapter) in Addon())
            {
                foreach (JObject quest in chapter["quests"])
                {
                    var original = baseChapter["quests"].FirstOrDefault(q => (string)q["id"] == (string)quest["id"]) as JObject;
                    Assert.True(original != null, $"{quest["id"]} in {file} is in {chapter["extends"]}");
                    Assert.True(JToken.DeepEquals(WithoutTasksOrPage(quest), WithoutTasksOrPage(original)), $"{quest["id"]} in {file} has drifted from {chapter["extends"]}: {WithoutTasksOrPage(quest).ToString(Newtonsoft.Json.Formatting.None)} vs {WithoutTasksOrPage(original).ToString(Newtonsoft.Json.Formatting.None)}");
                }
            }
        }

        static JObject WithoutTasksOrPage(JObject quest)
        {
            var rest = (JObject)quest.DeepClone();
            rest.Remove("tasks");
            rest.Remove("page");
            return rest;
        }

        /// <summary>The game's own bowl recipe, for natural clay, which Clayworks has make a wet bowl of its own.</summary>
        [VsTest]
        public void FormingABowlCounts()
        {
            var recipe = Sapi.GetClayformingRecipes().First(r =>
                r.Ingredient?.Code.Domain == "game" && r.Output.ResolvedItemstack?.Collectible.Code.Path.StartsWith("bowl-raw-") == true);
            Assert.Equal("clayworks", recipe.Output.ResolvedItemstack.Collectible.Code.Domain, "Clayworks makes the bowl");

            StationTests.FinishClayForm(P(7, 1, 3), recipe, Me);

            Assert.True(Finished("form-bowl"), $"form-bowl finished, but it is {Engine.StateOf(Me.PlayerUID, "questline:form-bowl")}");
        }

        /// <summary>Dyed clay stays Clayworks' to the kiln, and fires into its own pottery.</summary>
        [VsTest(TimeoutMs = 30000)]
        public async Task ClayworksFiredPotteryCounts()
        {
            var hotbar = Me.InventoryManager.GetHotbarInventory();
            void Hold(int slot, string code)
            {
                hotbar[slot].Itemstack = World.Stack(code);
                hotbar[slot].MarkDirty();
            }
            Hold(0, "clayworks:bowl-azure-fired4");
            Hold(1, "clayworks:jug-pink-fired4");
            Hold(2, "clayworks:crock-fired4-green-east");
            Hold(3, "clayworks:wateringcancolored-orange-fired4");

            await Until(() => Finished("fire-pottery"), 60, "a dyed bowl, fired");
            await Until(() => Finished("make-jug"), 60, "a dyed jug, fired");
            await Until(() => Finished("fire-crock"), 60, "a dyed crock, fired");
            await Until(() => Finished("make-watering-can"), 60, "a dyed watering can, fired");
        }

        [VsTest(TimeoutMs = 30000)]
        public async Task TheGamesOwnFiredPotteryStillCounts()
        {
            var slot = Me.InventoryManager.GetHotbarInventory()[0];
            slot.Itemstack = World.Stack("game:bowl-blue-fired");
            slot.MarkDirty();
            await Until(() => Finished("fire-pottery"), 60, "a natural clay bowl, fired");
        }
    }
}
