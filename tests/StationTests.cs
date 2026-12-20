using System;
using System.Linq;
using System.Threading.Tasks;
using System.Reflection;
using questline;
using questline.Model;
using questline.Server;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.GameContent;
using VsTestkit.Testing;
using static VsTestkit.Testing.Vs;

namespace Questline.Tests
{
    /// <summary>
    /// Each crafting station's finish, credited through StationPatches. Every test sets a real
    /// block entity up so its own finish method completes a real recipe, then calls that method,
    /// so a patch aimed at a moved or renamed method fails here rather than in someone's world.
    /// The qltest "stations" chapter has one never-ending quest per task type to count into.
    /// </summary>
    [RequiresClient, SingleplayerOnly]
    public class StationTests
    {
        static QuestEngine Engine => Sapi.ModLoader.GetModSystem<QuestlineModSystem>().Engine;
        static IServerPlayer Me => (IServerPlayer)Player.Me;

        // Plain reflection, not Harmony's helpers: on a dedicated server the in-game compiler
        // can't see 0Harmony, so a test that names it doesn't compile there.
        const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        static FieldInfo Field(System.Type type, string name) => type.GetField(name, Any);
        static MethodInfo Method(System.Type type, string name) => type.GetMethod(name, Any);

        /// <summary>The methods StationPatches patches: three more of Toolsmith's when it's installed.</summary>
        public static int StationPatchCount(ICoreAPI api) => 11 + (api.ModLoader.IsModEnabled("toolsmith") ? 3 : 0) + StationPatches.IgniteTargets().Count();

        static int Progress(string type) => Engine.ProgressOf(Me.PlayerUID).Find("qltest:station-" + type)?.Tasks[0] ?? 0;

        [BeforeEach]
        public async Task StartFresh()
        {
            await OnServer();
            Fixture.Require(Sapi, Engine.Registry.Get("qltest:station-craft") != null);
            Engine.Reset(Me);
        }

        [VsTest]
        public void EveryPatchAttachesOnce()
        {
            // In singleplayer both sides share the assembly; patching from Start() would double up.
            var attached = StationPatches.Attached();
            foreach (var (method, prefixes, postfixes) in attached)
            {
                Log($"{method}: {prefixes} prefix, {postfixes} postfix");
                Assert.True(prefixes <= 1 && postfixes <= 1, $"{method} is patched more than once");
            }
            Assert.Equal(StationPatchCount(Sapi), attached.Count, "every station patch attached");
        }

        [VsTest(TimeoutMs = 30000)]
        public async Task ShiftClickGridCraftingCountsEveryBatch()
        {
            var recipe = Sapi.World.GridRecipes.First(r =>
                r.Width == 1 && r.Height == 1 && r.ResolvedIngredients?.Length == 1
                && r.ResolvedIngredients[0] is { IsTool: false, IsWildCard: false, Quantity: 1, ResolvedItemStack: not null }
                && r.Output.ResolvedItemStack?.StackSize > 0);
            Log($"recipe: {recipe.ResolvedIngredients[0].Code} -> {recipe.Output.ResolvedItemStack.StackSize}x {recipe.Output.Code}");

            var grid = Me.InventoryManager.GetOwnInventory(GlobalConstants.craftingInvClassName);
            var output = grid[grid.Count - 1];
            var ingredient = recipe.ResolvedIngredients[0].ResolvedItemStack.Clone();
            ingredient.StackSize = 5;
            grid[0].Itemstack = ingredient;
            grid[0].MarkDirty();
            await Until(() => output.Itemstack != null, 20, "the grid to find the recipe");

            var sink = new DummySlot();
            var op = new ItemStackMoveOperation(Sapi.World, EnumMouseButton.Left, EnumModifierKey.SHIFT, EnumMergePriority.AutoMerge, output.StackSize)
            {
                ActingPlayer = Me
            };
            output.TryPutInto(sink, ref op);

            Log($"made {sink.StackSize}, credited {Progress("craft")}");
            Assert.Greater(sink.StackSize, recipe.Output.ResolvedItemStack.StackSize, "more than one batch");
            Assert.Equal(sink.StackSize, Progress("craft"));
            grid[0].Itemstack = null;
            grid[0].MarkDirty();
        }

        [VsTest]
        public void FinishingOnTheAnvilCountsAsSmithing()
        {
            World.SetBlock("game:anvil-copper", P(3, 1, 3));
            var anvil = World.BE<BlockEntityAnvil>(P(3, 1, 3));
            var recipe = Sapi.GetSmithingRecipes().First(r => r.Output.ResolvedItemstack != null);

            anvil.SelectedRecipeId = recipe.RecipeId;
            Field(typeof(BlockEntityAnvil), "workItemStack").SetValue(anvil, World.Stack("game:ingot-copper"));
            var target = anvil.recipeVoxels;
            int layers = Math.Min(6, recipe.QuantityLayers);
            for (int x = 0; x < 16; x++)
                for (int y = 0; y < 6; y++)
                    for (int z = 0; z < 16; z++)
                        anvil.Voxels[x, y, z] = (byte)(y < layers && target[x, y, z] ? EnumVoxelMaterial.Metal : EnumVoxelMaterial.Empty);

            anvil.CheckIfFinished(Me);

            Assert.Equal(-1, anvil.SelectedRecipeId, "the anvil finished the recipe");
            Assert.Equal(recipe.Output.ResolvedItemstack.StackSize, Progress("smith"));
        }

        [VsTest]
        public void FinishingAKnappingCounts()
        {
            World.SetBlock("game:knappingsurface", P(5, 1, 3));
            var surface = World.BE<BlockEntityKnappingSurface>(P(5, 1, 3));
            var recipe = Sapi.GetKnappingRecipes().First(r => r.Output.ResolvedItemstack?.Class == EnumItemClass.Item);

            Field(typeof(BlockEntityKnappingSurface), "selectedRecipeId").SetValue(surface, recipe.RecipeId);
            for (int x = 0; x < 16; x++)
                for (int z = 0; z < 16; z++)
                    surface.Voxels[x, z] = recipe.Voxels[x, 0, z];

            surface.CheckIfFinished(Me);

            Assert.Equal(recipe.Output.ResolvedItemstack.StackSize, Progress("knap"));
        }

        /// <summary>
        /// The station's quest counts clay forming in any domain: Clayworks makes everything
        /// clay-formed under its own codes, and with it loaded this recipe is one of those.
        /// </summary>
        [VsTest]
        public void FinishingAClayFormCountsEvenForPottery()
        {
            // Ground-storable pottery is the case the game's own event misses.
            var recipe = Sapi.GetClayformingRecipes().First(r =>
                r.Output.ResolvedItemstack?.Collectible.GetBehavior<CollectibleBehaviorGroundStorable>() != null);
            Log($"recipe: {recipe.Output.ResolvedItemstack.Collectible.Code}");

            FinishClayForm(P(7, 1, 3), recipe, Me);

            Assert.Equal(recipe.Output.ResolvedItemstack.StackSize, Progress("clayform"));
        }

        /// <summary>A clay form set up at a position with every voxel of a recipe in place, then finished by a player.</summary>
        public static void FinishClayForm(BlockPos pos, ClayFormingRecipe recipe, IPlayer by)
        {
            World.SetBlock("game:clayform", pos);
            var form = World.BE<BlockEntityClayForm>(pos);
            Field(typeof(BlockEntityClayForm), "selectedRecipeId").SetValue(form, recipe.RecipeId);
            Field(typeof(BlockEntityClayForm), "selectedRecipe").SetValue(form, recipe);
            for (int x = 0; x < 16; x++)
                for (int y = 0; y < 16; y++)
                    for (int z = 0; z < 16; z++)
                        form.Voxels[x, y, z] = recipe.Voxels[x, y, z];
            form.CheckIfFinished(by, 0);
        }

        [VsTest]
        public void TakingFromAFirepitCountsAsCooking()
        {
            World.SetBlock("game:firepit-extinct", P(9, 1, 3));
            var firepit = World.BE<BlockEntityFirepit>(P(9, 1, 3));
            var outputSlot = firepit.Inventory[2];
            outputSlot.Itemstack = World.Stack("game:ingot-copper", 3);

            var op = new ItemStackMoveOperation(Sapi.World, EnumMouseButton.Left, 0, EnumMergePriority.AutoMerge, 3) { ActingPlayer = Me };
            outputSlot.TryPutInto(new DummySlot(), ref op);

            Assert.Equal(3, Progress("cook"));

            // Other slots don't count: putting into the fuel slot is not cooking.
            var fuel = new DummySlot(World.Stack("game:firewood", 2));
            var op2 = new ItemStackMoveOperation(Sapi.World, EnumMouseButton.Left, 0, EnumMergePriority.AutoMerge, 2) { ActingPlayer = Me };
            firepit.Inventory[0].TryPutInto(fuel, ref op2);
            Assert.Equal(3, Progress("cook"));
        }

        /// <summary>
        /// A block lit counts as ignited under the code it had before it caught, whatever lit it:
        /// the patch is on the block, so another mod's lighter counts as a firestarter does.
        /// </summary>
        [VsTest]
        public void LightingAFirepitCountsAsIgniting()
        {
            var targets = StationPatches.IgniteTargets().Select(m => m.DeclaringType.Name).ToList();
            foreach (string type in new[] { "BlockFirepit", "BlockForge", "BlockPitkiln", "BlockTorch" })
            {
                Assert.True(targets.Contains(type), type + " can be lit");
            }

            var pos = P(17, 1, 3);
            World.SetBlock("game:firepit-cold", pos);
            var ignitable = Ignitable(pos);
            var handling = EnumHandling.PassThrough;

            // A firepit with nothing to burn can't be lit.
            ignitable.OnTryIgniteBlockOver(Me.Entity, pos, 5, ref handling);
            Assert.Equal(0, Progress("ignite"), "an empty firepit");

            World.BE<BlockEntityFirepit>(pos).Inventory[0].Itemstack = World.Stack("game:firewood", 2);
            handling = EnumHandling.PassThrough;
            ignitable.OnTryIgniteBlockOver(Me.Entity, pos, 5, ref handling);
            Assert.Equal(1, Progress("ignite"));
            Assert.Equal(EnumHandling.PreventDefault, handling, "the firepit's own answer");
            Assert.True(Engine.ProgressOf(Me.PlayerUID).History.ContainsKey(PlayerProgress.HistoryKey("ignite", "game:firepit-cold")), "kept under the code it had");

            // A fire spreading on its own has no one to credit.
            ignitable.OnTryIgniteBlockOver(null, pos, 5, ref handling);
            Assert.Equal(1, Progress("ignite"));
        }

        /// <summary>
        /// A torch held to a block with shift lights it after three seconds whatever the block is, so
        /// the block has to say it could be lit: a torch already burning isn't lit again.
        /// </summary>
        [VsTest]
        public void LightingWhatAlreadyBurnsCountsForNothing()
        {
            var pos = P(18, 1, 3);
            World.SetBlock("game:torch-basic-lit-up", pos);
            var handling = EnumHandling.PassThrough;
            Ignitable(pos).OnTryIgniteBlockOver(Me.Entity, pos, 5, ref handling);
            Assert.Equal(0, Progress("ignite"), "a lit torch");

            World.SetBlock("game:torch-basic-extinct-up", pos);
            handling = EnumHandling.PassThrough;
            Ignitable(pos).OnTryIgniteBlockOver(Me.Entity, pos, 5, ref handling);
            Assert.Equal(1, Progress("ignite"), "an extinct one");
            Assert.Equal(EnumHandling.PreventDefault, handling, "the torch's own answer");
        }

        /// <summary>
        /// Issue #2. A pit kiln answers PreventDefault so the torch lighting it sets no fire of its
        /// own; the patch once wrote PassThrough back over that, and the torch's fire on top burned
        /// out after 2,000 seconds taking the kiln and its pottery with it. Lit the way a player
        /// lights it, with a torch held to it, nothing but the kiln may catch.
        /// </summary>
        [VsTest]
        public void LightingAPitKilnWithATorchSetsNoOtherFire()
        {
            var pos = P(19, 1, 3);
            World.SetBlock("game:air", pos.UpCopy());
            World.SetBlock("game:pitkiln", pos);
            try
            {
                var torch = World.Block("game:torch-basic-lit-up").GetBehavior<BlockBehaviorCanIgnite>();
                var slot = new DummySlot(World.Stack("game:torch-basic-lit-up"));
                var aimed = new BlockSelection { Position = pos, Face = BlockFacing.UP, HitPosition = new Vec3d(0.5, 1, 0.5) };
                var handling = EnumHandling.PassThrough;
                torch.OnHeldInteractStop(4, slot, Me.Entity, aimed, null, ref handling);

                Assert.True(World.BE<BlockEntityPitKiln>(pos).Lit, "the kiln is lit");
                Assert.Equal("game:air", World.BlockCode(pos.UpCopy()), "no fire of the torch's own on top");
                // No credit to check: a kiln with no walls or fuel says it can't be lit, though it
                // catches when told to. LightingAFirepitCountsAsIgniting covers the credit.
            }
            finally
            {
                World.SetBlock("game:air", pos);
                World.SetBlock("game:air", pos.UpCopy());
            }
        }

        static IIgnitable Ignitable(BlockPos pos) => Sapi.World.BlockAccessor.GetBlock(pos).GetInterface<IIgnitable>(Sapi.World, pos);

        [VsTest]
        public void TakingFromMoldsCountsAsSmelting()
        {
            World.SetBlock("game:toolmold-blue-fired-axe", P(11, 1, 3));
            var toolMold = World.BE<BlockEntityToolMold>(P(11, 1, 3));
            toolMold.MetalContent = World.Stack("game:ingot-copper");
            toolMold.FillLevel = (int)Field(typeof(BlockEntityToolMold), "requiredUnits").GetValue(toolMold);
            Method(typeof(BlockEntityToolMold), "TryTakeContents").Invoke(toolMold, [Me]);
            Assert.Equal(0, toolMold.FillLevel, "the tool mold was emptied");
            Assert.Equal(1, Progress("smelt"));

            World.SetBlock("game:ingotmold-blue-fired", P(13, 1, 3));
            var ingotMold = World.BE<BlockEntityIngotMold>(P(13, 1, 3));
            ingotMold.ContentsLeft = World.Stack("game:ingot-copper");
            ingotMold.FillLevelLeft = ingotMold.RequiredUnits;
            Method(typeof(BlockEntityIngotMold), "TryTakeIngot").Invoke(ingotMold, [Me, new Vec3d(0.25, 0.1, 0.5)]);
            Assert.Equal(0, ingotMold.FillLevelLeft, "the left ingot was taken");
            Assert.Equal(2, Progress("smelt"));
        }

        [VsTest]
        public void BreakingAnAnvilOutOfItsMoldCountsAsSmelting()
        {
            // The anvil mold refuses a right-click; breaking it is the only way the anvil comes out.
            var pos = FullAnvilMold(P(15, 1, 3));
            BreakAs(EnumGameMode.Survival, pos);
            Assert.Equal(1, Progress("smelt"));
        }

        [VsTest]
        public void BreakingAMoldInCreativeOrWithAChiselCountsNothing()
        {
            // Creative drops nothing.
            var pos = FullAnvilMold(P(15, 1, 5));
            BreakAs(EnumGameMode.Creative, pos);
            Assert.Equal(0, Progress("smelt"), "a creative break");

            // A chisel, with a hammer in the other hand, takes metal bits and leaves the mold.
            pos = FullAnvilMold(P(15, 1, 7));
            var hand = Me.InventoryManager.ActiveHotbarSlot;
            var offhand = Me.Entity.LeftHandItemSlot;
            var (held, offheld) = (hand.Itemstack, offhand.Itemstack);
            hand.Itemstack = World.Stack("game:chisel-copper");
            offhand.Itemstack = World.Stack("game:hammer-copper");
            try { BreakAs(EnumGameMode.Survival, pos); }
            finally { (hand.Itemstack, offhand.Itemstack) = (held, offheld); }
            Assert.Equal(0, World.BE<BlockEntityToolMold>(pos).FillLevel, "the chisel emptied the mold");
            Assert.Equal(0, Progress("smelt"), "a chiselled mold");
        }

        static BlockPos FullAnvilMold(BlockPos pos)
        {
            World.SetBlock("game:toolmold-blue-fired-anvil", pos);
            var mold = World.BE<BlockEntityToolMold>(pos);
            Assert.True(mold.BreaksWhenFilled, "the anvil mold breaks when filled");
            mold.MetalContent = World.Stack("game:ingot-copper");
            mold.FillLevel = (int)Field(typeof(BlockEntityToolMold), "requiredUnits").GetValue(mold);
            return pos;
        }

        // The test world may be creative, so each break says which mode it is in.
        static void BreakAs(EnumGameMode mode, BlockPos pos)
        {
            var was = Me.WorldData.CurrentGameMode;
            Me.WorldData.CurrentGameMode = mode;
            try { Sapi.World.BlockAccessor.GetBlock(pos).OnBlockBroken(Sapi.World, pos, Me); }
            finally { Me.WorldData.CurrentGameMode = was; }
        }

        /// <summary>
        /// A crop on farmland is a harvest, credited with what it drops; the same crop growing wild
        /// is foraging, and so is any crop broken in creative.
        /// </summary>
        [VsTest]
        public void OnlyCropsOnFarmlandCountAsHarvests()
        {
            var farmed = Crop(P(3, 1, 11), "game:farmland-moist-medium");
            BreakAs(EnumGameMode.Survival, farmed);
            int harvested = Progress("harvest");
            Log($"a farmed spelt crop credited {harvested}");
            Assert.True(harvested > 0, "a ripe crop on farmland");
            Assert.True(Engine.ProgressOf(Me.PlayerUID).History.ContainsKey(PlayerProgress.HistoryKey("harvest", "game:grain-spelt")), "credited with its grain");

            // A wild crop gives less, but still gives: otherwise this would pass with nothing to refuse.
            var wild = Crop(P(5, 1, 11), "game:soil-medium-none");
            foreach (var left in LooseAround(wild)) left.Die(EnumDespawnReason.Removed);   // a past run's
            BreakAs(EnumGameMode.Survival, wild);
            Assert.True(DroppedAround(wild) > 0, "the wild crop dropped something");
            Assert.Equal(harvested, Progress("harvest"), "a wild crop");

            // The game asks a creative break for no drops at all; this holds that it still doesn't.
            BreakAs(EnumGameMode.Creative, Crop(P(7, 1, 11), "game:farmland-moist-medium"));
            Assert.Equal(harvested, Progress("harvest"), "a creative break");
        }

        /// <summary>A scythe breaks the crops around the one it hits, and each is credited with what it dropped.</summary>
        [VsTest]
        public void AScytheHarvestsEveryCropItCuts()
        {
            var first = Crop(P(9, 1, 14), "game:farmland-moist-medium");
            var second = Crop(P(10, 1, 14), "game:farmland-moist-medium");
            foreach (var left in LooseAround(first, 1.6)) left.Die(EnumDespawnReason.Removed);   // a past run's
            var hand = Me.InventoryManager.ActiveHotbarSlot;
            var held = hand.Itemstack;
            var was = Me.WorldData.CurrentGameMode;
            hand.Itemstack = World.Stack("game:scythe-copper");
            Me.WorldData.CurrentGameMode = EnumGameMode.Survival;
            try
            {
                var selection = new BlockSelection { Position = first, HitPosition = new Vec3d(0.5, 0.1, 0.5) };
                hand.Itemstack.Collectible.OnBlockBrokenWith(Sapi.World, Me.Entity, hand, selection);
            }
            finally { (hand.Itemstack, Me.WorldData.CurrentGameMode) = (held, was); }

            Assert.Equal(0, Sapi.World.BlockAccessor.GetBlock(first).BlockId, "the crop hit");
            Assert.Equal(0, Sapi.World.BlockAccessor.GetBlock(second).BlockId, "the crop beside it");
            int dropped = DroppedAround(first, 1.6);
            Log($"two crops dropped {dropped}");
            Assert.Equal(dropped, Progress("harvest"), "every drop of both crops");
        }

        /// <summary>
        /// How much spelt lies loose within reach of a block. Only spelt: a scythe also cuts any
        /// grass nearby, which drops things no harvest should count.
        /// </summary>
        static int DroppedAround(BlockPos pos, double reach = 0.9) => LooseAround(pos, reach)
            .Select(e => e.Itemstack).Where(s => s?.Collectible.Code.Path.EndsWith("-spelt") == true).Sum(s => s.StackSize);

        static EntityItem[] LooseAround(BlockPos pos, double reach = 0.9) => Sapi.World
            .GetEntitiesAround(pos.ToVec3d().Add(0.5, 0.5, 0.5), (float)reach, 1, e => e is EntityItem { Alive: true })
            .Cast<EntityItem>().ToArray();

        static BlockPos Crop(BlockPos pos, string ground)
        {
            World.SetBlock(ground, pos.DownCopy());
            World.SetBlock("game:crop-spelt-9", pos);
            return pos;
        }

        [VsTest]
        public void BreakingABloomeryWithABloomCountsAsSmelting()
        {
            World.SetBlock("game:bloomerybase-north", P(3, 1, 8));
            var bloomery = World.BE<BlockEntityBloomery>(P(3, 1, 8));
            ((InventoryGeneric)Field(typeof(BlockEntityBloomery), "bloomeryInv").GetValue(bloomery))[2].Itemstack = World.Stack("game:ironbloom");

            bloomery.OnBlockBroken(Me);

            Assert.Equal(1, Progress("smelt"));
        }
    }
}
