using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using questline;
using questline.Client;
using questline.Model;
using questline.Server;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using VsTestkit.Testing;
using static VsTestkit.Testing.Vs;

namespace Questline.Tests
{
    /// <summary>
    /// The quest engine against the qltest fixture chapters: loading and validation, each task
    /// type through the real game events, claiming, and the client's copy of the state.
    /// Run with --mods tests/fixtures/Mods.
    /// </summary>
    [RequiresClient, SingleplayerOnly]
    public class EngineTests
    {
        const string GatherFlint = "qltest:gather-flint";
        const string DigSoil = "qltest:dig-soil";
        const string LayCobble = "qltest:lay-cobble";
        const string Hunt = "qltest:hunt";
        const string ReadTheBook = "qltest:read-the-book";
        const string TradeSticks = "qltest:trade-sticks";
        const string TwoOfThree = "qltest:two-of-three";
        const string Secret = "qltest:secret";

        static QuestEngine Engine => Sapi.ModLoader.GetModSystem<QuestlineModSystem>().Engine;
        static QuestClient Client => Capi.ModLoader.GetModSystem<QuestlineModSystem>().Client;
        static IServerPlayer Me => (IServerPlayer)Player.Me;
        static QuestState StateOf(string id) => Engine.StateOf(Me.PlayerUID, id);

        [BeforeEach]
        public async Task StartFresh()
        {
            await OnServer();
            Fixture.Require(Sapi, Engine.Registry.Get(GatherFlint) != null);
            foreach (var slot in Carried())
            {
                if (slot.Itemstack == null) continue;
                slot.Itemstack = null;
                slot.MarkDirty();
            }
            Fixture.StrictLocking(Engine);
            Engine.Reset(Me);
            await Ticks(2);
        }

        [AfterEach]
        public void BackToTheDefault() => Fixture.RestoreLocking(Engine);

        [VsTest]
        public void RegistryFindsAQuestWithoutItsDomain()
        {
            var registry = Engine.Registry;
            Assert.Equal(GatherFlint, registry.Find(GatherFlint)?.Id, "the full id");
            Assert.Equal("qltest:station-craft", registry.Find("station-craft")?.Id, "the id without its domain");
            Assert.Equal("questline:gather-flint", registry.Find("gather-flint")?.Id, "the default questline's, when two domains share the id");
            Assert.Equal(GatherFlint, registry.Find("qltest:pick-up-flint")?.Id, "an alias");
            Assert.Equal(GatherFlint, registry.Find("pick-up-flint")?.Id, "an alias without its domain");
            Assert.Null(registry.Find("qltest:no-such-quest"));
            Assert.Null(registry.Find("no-such-quest"));
        }

        [VsTest]
        public void LoadsChaptersAndDisablesBrokenQuests()
        {
            var registry = Engine.Registry;
            foreach (var problem in Engine.Problems) Log(problem);

            Assert.Equal(8, registry.ChaptersById["qltest:basics"].Quests.Count);
            Assert.NotNull(registry.Get("qltest:fine"), "a valid quest beside broken ones");
            Assert.False(registry.ChaptersById.ContainsKey("qltest:gated"), "chapter gated on a missing mod");

            foreach (var id in new[] { "unknown-prereq", "unknown-task", "unknown-item", "cycle-a", "cycle-b", "unknown-structure", "unnamed-structure" })
            {
                Assert.True(registry.Get("qltest:" + id) == null, $"{id} should be disabled");
                Assert.True(Engine.Problems.Any(p => p.StartsWith("qltest:" + id + ":")), $"{id} should be reported");
            }

            // A missing page image is only a warning: the quest still loads.
            Assert.True(Engine.Problems.Any(p => p.StartsWith("qltest:fine:") && p.Contains("missing.png")), "missing page image reported");

            // Loads, but is reported as never able to unlock.
            Assert.NotNull(registry.Get("qltest:needs-missing-mod"));
            Assert.True(Engine.Problems.Any(p => p.StartsWith("qltest:needs-missing-mod:") && p.Contains("never unlock")));
        }

        [VsTest(TimeoutMs = 30000)]
        public async Task ObtainTaskFollowsWhatThePlayerCarries()
        {
            Assert.Equal(QuestState.Available, StateOf(GatherFlint));

            await Player.Hold("game:flint", 2);
            await Until(() => StateOf(GatherFlint) == QuestState.InProgress, 60, "two flint counted");
            Assert.Equal(2, Engine.ProgressOf(Me.PlayerUID).Find(GatherFlint).Tasks[0]);

            await Player.Hold("game:flint", 3);
            await Until(() => StateOf(GatherFlint) == QuestState.Claimable, 60, "three flint completes the quest");

            // Dropping the flint afterwards doesn't undo it.
            await Player.Hold("game:stick", 1);
            await Ticks(30);
            Assert.Equal(QuestState.Claimable, StateOf(GatherFlint));

            await Until(() => Client.StateOf(GatherFlint) == QuestState.Claimable, 60, "the client to hear about it");
        }

        [VsTest]
        public void ClaimingGivesTheRewardOnce()
        {
            Engine.ForceComplete(Me, GatherFlint);
            Assert.Equal(QuestState.Claimable, StateOf(GatherFlint));

            Assert.Equal(null, Engine.Claim(Me, GatherFlint, null));
            Assert.Equal(QuestState.Done, StateOf(GatherFlint));
            Assert.Equal(4, CountCarried("game:stick"));

            Assert.NotNull(Engine.Claim(Me, GatherFlint, null), "a second claim");
            Assert.Equal(4, CountCarried("game:stick"));
        }

        /// <summary>
        /// Open locking, the default: a quest waits for nothing but the mods, stages and discoveries
        /// it needs. The quests before it only suggest an order.
        /// </summary>
        [VsTest]
        public void OpenLockingLeavesOnlyModsStagesAndDiscoveries()
        {
            Engine.Config.Locking = QuestlineConfig.OpenLocking;
            Assert.Equal(QuestState.Available, StateOf(DigSoil), "a quest after one not done");
            Assert.Equal(QuestState.Available, StateOf("qltest:cu-after-server"), "a quest after a server quest not done");
            Assert.Equal(QuestState.Locked, StateOf("qltest:cu-gated"), "a stage still gates");
            Assert.Equal(QuestState.Locked, StateOf("qltest:cu-undiscovered"), "a discovery still gates");
            Assert.Equal(QuestState.Locked, StateOf("qltest:needs-missing-mod"), "a missing mod still gates");

            Engine.Config.Locking = QuestlineConfig.StrictLocking;
            Assert.Equal(QuestState.Locked, StateOf(DigSoil), "strict locking holds it back");
        }

        [VsTest]
        public void UnlockingUnderOpenLockingMeetsOnlyWhatLocks()
        {
            Engine.Config.Locking = QuestlineConfig.OpenLocking;
            Engine.Unlock(Me.PlayerUID, DigSoil);
            Assert.Equal(QuestState.Available, StateOf(DigSoil));
            Assert.False(Engine.IsComplete(Me.PlayerUID, GatherFlint), "the quest before it, left undone");

            Engine.Unlock(Me.PlayerUID, "qltest:cu-gated");
            Assert.True(Engine.HasStage(Me.PlayerUID, "qltest:cu-stage"), "the stage it waits for");
            Assert.False(Engine.IsComplete(Me.PlayerUID, "qltest:cu-staged"), "the quest that gives the stage");
        }

        [VsTest(TimeoutMs = 30000)]
        public async Task AThingHeldBeforeItsQuestUnlocksCounts()
        {
            // cu-after-server asks for one bone and waits for a server quest.
            await Player.Hold("game:bone", 1);
            await Until(() => Engine.HasDiscovered(Me.PlayerUID, "game:bone"), 60, "the bone noticed");
            await Player.Hold("game:stick", 1);
            await Ticks(5);
            Assert.Equal(QuestState.Locked, StateOf("qltest:cu-after-server"));
            try
            {
                Engine.ForceComplete(Me, "qltest:cu-server");
                await Until(() => StateOf("qltest:cu-after-server") >= QuestState.Claimable, 60, "the bone put down before it unlocked");
            }
            finally
            {
                // A server quest outlives a player's reset.
                Engine.Reset(Me.PlayerUID, "qltest:cu-server");
            }
        }

        [VsTest(TimeoutMs = 30000)]
        public async Task AThingHadOnceStaysHad()
        {
            // cu-pair asks for one rot and one dry grass; the rot is put down before the grass is had.
            await Player.Hold("game:rot", 1);
            await Until(() => Engine.ProgressOf(Me.PlayerUID).Find("qltest:cu-pair")?.Tasks[0] == 1, 60, "the rot had");
            await Player.Hold("game:drygrass", 1);
            await Until(() => StateOf("qltest:cu-pair") >= QuestState.Claimable, 60, "the rot still counted with the grass");
        }

        [VsTest(TimeoutMs = 30000)]
        public async Task CatchingUpCompletesWhatTheInventoryProves()
        {
            // gather-flint is open, and a tick's inventory scan would complete it the ordinary way
            // first: no await between filling the slots and catching up.
            var done = CatchUpCarrying(("qltest:gizmo-part", 1), ("game:flint", 3));

            // A crafted part proves its quest was done, and nothing about the gizmo quest before it.
            Assert.True(done.Contains("qltest:check-late-part"), "the quest the part proves");
            Assert.False(done.Contains("qltest:check-early-gizmo"), "the quest before it, which nothing carried proves");
            Assert.False(done.Contains("qltest:check-gizmo-after"), "a gizmo quest nothing carried proves");

            // The rewards wait in the book.
            Assert.Equal(QuestState.Claimable, StateOf(GatherFlint));
            Assert.Equal(0, CountCarried("game:stick"), "nothing given before the claim");

            // Not proven: a count the inventory doesn't reach, a break task, a checkbox.
            Assert.False(done.Contains("qltest:station-craft"), "a count the inventory doesn't reach");
            Assert.Equal(QuestState.Available, StateOf(DigSoil));
            Assert.Equal(QuestState.Available, StateOf(ReadTheBook));

            await Until(() => Client.StateOf(GatherFlint) == QuestState.Claimable, 60, "the client to hear about it");
        }

        [VsTest]
        public void CatchingUpTakesNeitherSideOfAChoiceOnTrust()
        {
            // cu-wax needs either quest; the honeycomb proves the second, and the first stays undone.
            var done = CatchUpCarrying(("game:beeswax", 1), ("game:honeycomb", 1));
            Assert.True(done.Contains("qltest:cu-wax"), "the proven quest");
            Assert.True(done.Contains("qltest:cu-harvest"), "the proven option");
            Assert.False(Engine.IsComplete(Me.PlayerUID, "qltest:cu-raid"), "the option nothing proves");

            // The wax alone proves its own quest, and neither option.
            Engine.Reset(Me);
            done = CatchUpCarrying(("game:beeswax", 1));
            Assert.True(done.Contains("qltest:cu-wax"), "the wax quest, proven by the wax");
            Assert.False(Engine.IsComplete(Me.PlayerUID, "qltest:cu-raid") || Engine.IsComplete(Me.PlayerUID, "qltest:cu-harvest"), "an option taken on trust");
        }

        [VsTest]
        public void CatchingUpLeavesStagesToTheClaim()
        {
            // cu-gated comes first in the chapter, before the quest whose stage opens it.
            var done = CatchUpCarrying(("game:feather", 1), ("game:resin", 1));
            Assert.True(done.Contains("qltest:cu-staged"), "the quest giving the stage");
            Assert.False(Engine.HasStage(Me.PlayerUID, "qltest:cu-stage"), "its stage, before its claim");
            Assert.False(done.Contains("qltest:cu-gated"), "the quest the stage opens, still shut");

            Assert.Equal(null, Engine.Claim(Me, "qltest:cu-staged", null));
            Assert.True(Engine.HasStage(Me.PlayerUID, "qltest:cu-stage"), "its stage, claimed");
            Assert.True(CatchUpCarrying(("game:feather", 1)).Contains("qltest:cu-gated"), "the quest the stage opened");
        }

        [VsTest]
        public void CatchingUpLeavesWhatItCantMeet()
        {
            // The bone proves both quests. One comes after a server quest, which isn't one player's
            // to complete, and is done all the same; the other waits for a discovery.
            var done = CatchUpCarrying(("game:bone", 1));
            Assert.True(done.Contains("qltest:cu-after-server"), "proven, whatever came before it");
            Assert.False(Engine.IsComplete(Me.PlayerUID, "qltest:cu-server"), "the server quest");
            Assert.False(done.Contains("qltest:cu-undiscovered"), "a quest waiting for a discovery");
            Assert.Equal(QuestState.Locked, StateOf("qltest:cu-undiscovered"));
        }

        [VsTest(TimeoutMs = 60000)]
        public async Task EarlierWorkCountsOnceTheQuestUnlocks()
        {
            // Free-standing blocks a few apart, so each aim has a clear line.
            BlockPos[] soil = [P(2, 1, 4), P(6, 1, 4)];
            foreach (var pos in soil) World.SetBlock("game:soil-medium-normal", pos);

            Assert.Equal(QuestState.Locked, StateOf(DigSoil));
            await Break(soil[0]);
            await Ticks(5);
            Assert.True(Engine.ProgressOf(Me.PlayerUID).Find(DigSoil) == null, "a locked quest took progress directly");

            Engine.ForceComplete(Me, GatherFlint);
            await Until(() => Engine.ProgressOf(Me.PlayerUID).Find(DigSoil)?.Tasks[0] == 1, 60, "the earlier break credited on unlock");

            await Break(soil[1]);
            // No rewards, so it goes straight to done.
            await Until(() => StateOf(DigSoil) == QuestState.Done, 60, "the second break completes it");
        }

        [VsTest(TimeoutMs = 60000)]
        public async Task WithEarlierWorkOffOnlyUnlockedWorkCounts()
        {
            Engine.Config.CreditEarlierWork = false;
            try
            {
                BlockPos[] soil = [P(2, 1, 4), P(6, 1, 4), P(10, 1, 4)];
                foreach (var pos in soil) World.SetBlock("game:soil-medium-normal", pos);

                await Break(soil[0]);
                Engine.ForceComplete(Me, GatherFlint);
                await Ticks(30);
                Assert.Equal(0, Engine.ProgressOf(Me.PlayerUID).Find(DigSoil)?.Tasks[0] ?? 0);

                await Break(soil[1]);
                await Break(soil[2]);
                await Until(() => StateOf(DigSoil) == QuestState.Done, 60, "two breaks after unlocking");
            }
            finally
            {
                Engine.Config.CreditEarlierWork = true;
            }
        }

        [VsTest(TimeoutMs = 30000)]
        public async Task WithItemRewardsOffQuestsGiveOnlyStages()
        {
            await Player.Hold("game:flint", 3);
            await Until(() => StateOf(GatherFlint) == QuestState.Claimable, 60, "with item rewards, a claim to make");

            Engine.Config.ItemRewards = false;
            try
            {
                Engine.Reload();
                var rewards = Engine.Registry.Quests.Values
                    .SelectMany(q => q.Rewards.SelectMany(r => r.Type == "choice" ? r.Options : [r]))
                    .ToList();
                Assert.Equal(0, rewards.Count(r => r.Type == "item"), "no item rewards, choices included");
                Assert.True(Engine.Registry.Get("qltest:forge-ahead").Rewards.Any(r => r.Type == "stage"), "stages stay");

                // Nothing left to give, so nothing to claim, and a claim gives nothing.
                Assert.Equal(QuestState.Done, StateOf(GatherFlint), "the waiting claim gone");
                Assert.Equal(null, Engine.Claim(Me, GatherFlint, null));
                Assert.Equal(0, CountCarried("game:stick"), "no sticks given");

                // A hand-in that gives nothing takes nothing.
                await Player.Hold("game:stick", 2);
                await Until(() => StateOf(TradeSticks) == QuestState.Done, 60, "the hand-in done without a claim");
                Assert.Equal(2, CountCarried("game:stick"), "the sticks kept");
            }
            finally
            {
                Engine.Config.ItemRewards = true;
                Engine.Reload();
            }
        }

        [VsTest]
        public void ReadConfigTakesTheFileOrKeepsTheSettings()
        {
            var running = Engine.Config;
            string file = Path.Combine(GamePaths.ModConfig, QuestlineConfig.FileName);
            try
            {
                Sapi.StoreModConfig(new QuestlineConfig { ItemRewards = false }, QuestlineConfig.FileName);
                Assert.Equal(null, Engine.ReadConfig());
                Assert.False(Engine.Config.ItemRewards, "the file's setting");
                // Strict is read from Locking; written out, it looked like a setting that did nothing.
                Assert.True(File.ReadAllText(file).Contains("\"Locking\""), "the file has Locking");
                Assert.False(File.ReadAllText(file).Contains("\"Strict\""), "and not Strict");

                // A file from 0.14.0 that a player set Strict in, expecting it to lock quests.
                File.WriteAllText(file, "{ \"Locking\": \"open\", \"Strict\": true, \"ItemRewards\": false }");
                Assert.Equal(null, Engine.ReadConfig());
                Assert.True(Engine.Config.Strict, "an old Strict: true locks");
                Assert.True(File.ReadAllText(file).Contains("\"strict\""), "saved back as Locking");
                Assert.False(File.ReadAllText(file).Contains("\"Strict\""), "without Strict");

                File.WriteAllText(file, "{ not json");
                Assert.NotNull(Engine.ReadConfig(), "an unreadable file");
                Assert.False(Engine.Config.ItemRewards, "the settings it had");
            }
            finally
            {
                Sapi.StoreModConfig(running, QuestlineConfig.FileName);
                Engine.ReadConfig();
            }
        }

        static async Task Break(BlockPos pos)
        {
            await Player.StandNear(pos, 2.5);
            await Interact.BreakBlock(pos);
        }

        [VsTest(TimeoutMs = 60000)]
        public async Task PlacingABlockCounts()
        {
            Engine.ForceComplete(Me, GatherFlint);
            await Player.StandNear(P(3, 1, 3));
            await Player.Hold("game:cobblestone-granite", 4);

            await Interact.UseBlock(P(3, 0, 3), BlockFacing.UP);
            await Until(() => StateOf(LayCobble) == QuestState.Done, 60, "a cobblestone placed");
        }

        [VsTest(TimeoutMs = 30000)]
        public async Task KillingCreditsThePlayerWhoDidIt()
        {
            Engine.ForceComplete(Me, DigSoil);
            Assert.Equal(QuestState.Available, StateOf(Hunt), "hunt needs any of dig-soil or lay-cobble");

            var chicken = World.SpawnEntity("game:chicken-hen", P(6, 1, 6));
            await Ticks(2);
            chicken.ReceiveDamage(new DamageSource
            {
                Source = EnumDamageSource.Player,
                SourceEntity = Me.Entity,
                CauseEntity = Me.Entity,
                Type = EnumDamageType.BluntAttack,
            }, 1000);

            await Until(() => StateOf(Hunt) == QuestState.Done, 60, "the chicken's death credited");
        }

        [VsTest]
        public void AtLeastNeedsTwoOfThree()
        {
            Engine.ForceComplete(Me, DigSoil);
            Assert.Equal(QuestState.Locked, StateOf(TwoOfThree));
            Engine.ForceComplete(Me, LayCobble);
            Assert.Equal(QuestState.Available, StateOf(TwoOfThree));
        }

        [VsTest(TimeoutMs = 30000)]
        public async Task CheckboxTicksFromTheClient()
        {
            await OnClient();
            Client.Check(ReadTheBook, 0);
            await OnServer();
            await Until(() => StateOf(ReadTheBook) == QuestState.Done, 60, "the server to accept the tick");

            // A checkbox request for a task that isn't a checkbox is ignored.
            Engine.ForceComplete(Me, GatherFlint);
            Engine.Check(Me, DigSoil, 0);
            Assert.Equal(QuestState.Available, StateOf(DigSoil));
        }

        [VsTest(TimeoutMs = 30000)]
        public async Task ChoiceRewardNeedsAPickAndTakesTheItems()
        {
            await Player.Hold("game:stick", 2);
            await Until(() => StateOf(TradeSticks) == QuestState.Claimable, 60, "two sticks carried");

            Assert.NotNull(Engine.Claim(Me, TradeSticks, null), "a claim with no pick");
            Assert.Equal(QuestState.Claimable, StateOf(TradeSticks));

            Assert.Equal(null, Engine.Claim(Me, TradeSticks, [1]));
            Assert.Equal(QuestState.Done, StateOf(TradeSticks));
            Assert.Equal(0, CountCarried("game:stick"));
            Assert.Equal(5, CountCarried("game:clay-blue"));
        }

        [VsTest(TimeoutMs = 30000)]
        public async Task ClientHidesSecretAndLockedQuests()
        {
            await Until(() => Client.Ready, 60, "definitions on the client");
            var registry = Client.Registry;

            Assert.False(Client.IsVisible(registry.Get(Secret)), "secret before completion");
            Assert.False(Client.IsVisible(registry.Get(TwoOfThree)), "whenUnlocked while locked");
            Assert.True(Client.IsVisible(registry.Get(DigSoil)), "an ordinary locked quest");

            Engine.Check(Me, Secret, 0);
            Engine.ForceComplete(Me, DigSoil);
            Engine.ForceComplete(Me, LayCobble);
            await Until(() => Client.StateOf(Secret) == QuestState.Done && Client.StateOf(TwoOfThree) == QuestState.Available, 60, "states on the client");

            Assert.True(Client.IsVisible(registry.Get(Secret)), "secret once done");
            Assert.True(Client.IsVisible(registry.Get(TwoOfThree)), "whenUnlocked once unlocked");
        }

        [VsTest]
        public void ProgressSurvivesASaveAndLoad()
        {
            Engine.ForceComplete(Me, GatherFlint);
            Engine.SaveProgress();

            Engine.Reset(Me);
            Assert.Equal(QuestState.Available, StateOf(GatherFlint));

            Engine.LoadProgress();
            Assert.Equal(QuestState.Claimable, StateOf(GatherFlint));
            Assert.Equal(3, Engine.ProgressOf(Me.PlayerUID).Find(GatherFlint).Tasks[0]);
        }

        static ItemSlot[] Carried() => new[] { GlobalConstants.hotBarInvClassName, GlobalConstants.backpackInvClassName }
            .Select(name => Me.InventoryManager.GetOwnInventory(name))
            .Where(inv => inv != null)
            .SelectMany(inv => inv)
            .ToArray();

        /// <summary>Carries only these stacks and catches up, in the same tick.</summary>
        static List<string> CatchUpCarrying(params (string Code, int Count)[] stacks)
        {
            var slots = Carried();
            for (int i = 0; i < slots.Length; i++)
            {
                slots[i].Itemstack = i < stacks.Length ? World.Stack(stacks[i].Code, stacks[i].Count) : null;
                slots[i].MarkDirty();
            }
            var done = Engine.CatchUp(Me);
            foreach (var id in done) Log(id);
            return done;
        }

        static int CountCarried(string code) => Carried()
            .Where(s => s.Itemstack?.Collectible.Code.ToString() == code)
            .Sum(s => s.StackSize);
    }
}
