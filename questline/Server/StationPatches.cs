using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.GameContent;

namespace questline.Server;

/// <summary>
/// What the game raises no event for is patched where it happens: each crafting station's finish,
/// a block lit, a crop harvested. Every patch is a postfix, with a prefix where the method clears
/// what it made, or a prefix alone where the method removes the block entity it would read (a
/// bloomery broken). Each reports to the engine on the server only: in singleplayer both sides run
/// the same patched methods. Where the method that makes a thing can't see the player, a patch on
/// its caller records who acts (Toolsmith's workbench).
/// docs/phase1-findings.md has the survey these targets came from.
/// </summary>
public static class StationPatches
{
    public const string HarmonyId = "com.dizzyd.questline";

    static QuestEngine engine;

    // Toolsmith's types, when it's installed; its patches stand down without them. Kept here, not
    // in a class of their own, because Apply finds patches among this class's direct nested types.
    static readonly Type ToolsmithUtility = AccessTools.TypeByName("Toolsmith.ToolTinkering.TinkeringUtility");
    static readonly Type ToolsmithWorkbench = AccessTools.TypeByName("Toolsmith.ToolTinkering.Blocks.BlockEntityWorkbench");

    /// <summary>
    /// Attaches each patch on its own, so one station whose method moved in a game update costs
    /// only that station's tasks, with a warning saying so, not the whole mod.
    /// </summary>
    public static Harmony Apply(QuestEngine questEngine, ILogger logger)
    {
        engine = questEngine;
        var harmony = new Harmony(HarmonyId);
        foreach (var patch in typeof(StationPatches).GetNestedTypes(BindingFlags.NonPublic).Where(t => t.IsDefined(typeof(HarmonyPatch))))
        {
            try
            {
                harmony.CreateClassProcessor(patch).Patch();
            }
            catch (Exception e)
            {
                logger.Warning("[questline] couldn't attach the {0} patch, so its tasks won't count: {1}", patch.Name, e.InnerException?.Message ?? e.Message);
            }
        }
        return harmony;
    }

    /// <summary>Every method carrying one of these patches, with how many of each kind are ours.</summary>
    public static List<(string Method, int Prefixes, int Postfixes)> Attached() => Harmony.GetAllPatchedMethods()
        .Select(m => (Method: m, Info: Harmony.GetPatchInfo(m)))
        .Select(p => ($"{p.Method.DeclaringType?.Name}.{p.Method.Name}",
            p.Info.Prefixes.Count(x => x.owner == HarmonyId), p.Info.Postfixes.Count(x => x.owner == HarmonyId)))
        .Where(p => p.Item2 + p.Item3 > 0)
        .ToList();

    static void Credit(IPlayer player, string type, ItemStack made, int? count = null)
    {
        if (player is not IServerPlayer serverPlayer || made?.Collectible == null) return;
        engine?.Report(serverPlayer, type, made.Collectible.Code, count ?? made.StackSize);
    }

    static bool OnServer(BlockEntity be) => be.Api?.Side == EnumAppSide.Server;

    /// <summary>
    /// Every grid craft, one call per batch: single clicks, shift-click runs, flips and leftovers
    /// all consume ingredients here. The game's own onitemcrafted event reports only the last
    /// batch of a shift-click. The method returns the recipe from 1.22.7 but nothing before, so
    /// the prefix reads the recipe it is about to consume instead.
    /// </summary>
    [HarmonyPatch]
    static class GridCraft
    {
        static readonly Type GridType = AccessTools.TypeByName("Vintagestory.Common.InventoryCraftingGrid");
        static readonly FieldInfo MatchingRecipe = AccessTools.Field(GridType, "MatchingRecipe");

        static MethodBase TargetMethod() => AccessTools.Method(GridType, "ConsumeIngredients");

        static void Prefix(InventoryBasePlayer __instance, ItemSlot outputSlot, out GridRecipe __state)
        {
            __state = __instance.Api?.Side == EnumAppSide.Server && outputSlot?.Itemstack != null
                ? MatchingRecipe.GetValue(__instance) as GridRecipe
                : null;
        }

        static void Postfix(InventoryBasePlayer __instance, GridRecipe __state)
        {
            if (__state != null) Credit(__instance.Player, "craft", __state.Output.ResolvedItemStack);
        }
    }

    // Anvil, knapping and clay forming all clear the selected recipe when the work is done, so
    // the prefix keeps it and the postfix credits only if it was cleared.

    [HarmonyPatch(typeof(BlockEntityAnvil), nameof(BlockEntityAnvil.CheckIfFinished))]
    static class Anvil
    {
        static void Prefix(BlockEntityAnvil __instance, out SmithingRecipe __state) => __state = __instance.SelectedRecipe;

        static void Postfix(BlockEntityAnvil __instance, IPlayer byPlayer, SmithingRecipe __state)
        {
            // A helve hammer finishes with no player, and nobody is credited.
            if (__state != null && __instance.SelectedRecipeId == -1 && OnServer(__instance)) Credit(byPlayer, "smith", __state.Output.ResolvedItemstack);
        }
    }

    [HarmonyPatch(typeof(BlockEntityKnappingSurface), nameof(BlockEntityKnappingSurface.CheckIfFinished))]
    static class Knapping
    {
        static void Prefix(BlockEntityKnappingSurface __instance, out KnappingRecipe __state) => __state = __instance.SelectedRecipe;

        static void Postfix(BlockEntityKnappingSurface __instance, IPlayer byPlayer, KnappingRecipe __state)
        {
            if (__state != null && __instance.SelectedRecipe == null && OnServer(__instance)) Credit(byPlayer, "knap", __state.Output.ResolvedItemstack);
        }
    }

    [HarmonyPatch(typeof(BlockEntityClayForm), nameof(BlockEntityClayForm.CheckIfFinished))]
    static class ClayForming
    {
        static void Prefix(BlockEntityClayForm __instance, out ClayFormingRecipe __state) => __state = __instance.SelectedRecipe;

        static void Postfix(BlockEntityClayForm __instance, IPlayer byPlayer, ClayFormingRecipe __state)
        {
            if (__state != null && __instance.SelectedRecipe == null && OnServer(__instance)) Credit(byPlayer, "clayform", __state.Output.ResolvedItemstack);
        }
    }

    /// <summary>Taking anything from a firepit's output slot, by click or shift-click: cooked food and smelted goods.</summary>
    [HarmonyPatch(typeof(ItemSlot), nameof(ItemSlot.TryPutInto), [typeof(ItemSlot), typeof(ItemStackMoveOperation)], [ArgumentType.Normal, ArgumentType.Ref])]
    static class FirepitOutput
    {
        static void Prefix(ItemSlot __instance, out ItemStack __state) =>
            __state = __instance is ItemSlotOutput && __instance.Inventory is InventorySmelting { Api.Side: EnumAppSide.Server } ? __instance.Itemstack : null;

        static void Postfix(int __result, ref ItemStackMoveOperation op, ItemStack __state)
        {
            if (__state != null && __result > 0) Credit(op.ActingPlayer, "cook", __state, __result);
        }
    }

    /// <summary>A hardened tool or plate taken from a tool mold.</summary>
    [HarmonyPatch(typeof(BlockEntityToolMold), "TryTakeContents")]
    static class ToolMold
    {
        static void Prefix(BlockEntityToolMold __instance, out List<ItemStack> __state)
        {
            // Copied: the method hands these very stacks to the player, who may empty them.
            __state = OnServer(__instance) && __instance.IsFull && __instance.IsHardened && !__instance.Shattered
                ? __instance.GetStateAwareMoldedStacks()?.Select(s => s.Clone()).ToList()
                : null;
        }

        static void Postfix(BlockEntityToolMold __instance, IPlayer byPlayer, List<ItemStack> __state)
        {
            if (__state == null || __instance.FillLevel != 0) return;
            foreach (var stack in __state) Credit(byPlayer, "smelt", stack);
        }
    }

    /// <summary>
    /// A cast broken out of its mold. An anvil's mold refuses a right-click and gives up the anvil
    /// only this way; any other full mold broken with a pickaxe drops its cast too. Creative drops
    /// nothing. A chisel and hammer take metal bits and leave the empty mold standing, and a block
    /// behavior can stop the break, so the postfix credits only once the mold is gone.
    /// </summary>
    [HarmonyPatch(typeof(BlockToolMold), nameof(BlockToolMold.OnBlockBroken))]
    static class ToolMoldBroken
    {
        static void Prefix(IWorldAccessor world, BlockPos pos, IPlayer byPlayer, out ItemStack[] __state)
        {
            __state = world.Side == EnumAppSide.Server && byPlayer?.WorldData.CurrentGameMode != EnumGameMode.Creative
                && world.BlockAccessor.GetBlockEntity(pos) is BlockEntityToolMold { IsFull: true, Shattered: false } mold
                ? mold.GetStateAwareMoldedStacks()
                : null;
        }

        static void Postfix(IWorldAccessor world, BlockPos pos, IPlayer byPlayer, ItemStack[] __state)
        {
            if (__state == null || world.BlockAccessor.GetBlock(pos).Id != 0) return;
            foreach (var stack in __state) Credit(byPlayer, "smelt", stack);
        }
    }

    /// <summary>An ingot taken from either side of an ingot mold.</summary>
    [HarmonyPatch(typeof(BlockEntityIngotMold), "TryTakeIngot")]
    static class IngotMold
    {
        static void Prefix(BlockEntityIngotMold __instance, out (ItemStack Left, ItemStack Right) __state)
        {
            __state = OnServer(__instance)
                ? (__instance.FillLevelLeft > 0 ? __instance.ContentsLeft?.Clone() : null, __instance.FillLevelRight > 0 ? __instance.ContentsRight?.Clone() : null)
                : (null, null);
        }

        static void Postfix(BlockEntityIngotMold __instance, IPlayer byPlayer, (ItemStack Left, ItemStack Right) __state)
        {
            if (__state.Left != null && __instance.FillLevelLeft == 0) Credit(byPlayer, "smelt", __state.Left, 1);
            if (__state.Right != null && __instance.FillLevelRight == 0) Credit(byPlayer, "smelt", __state.Right, 1);
        }
    }

    /// <summary>The bloom comes out of a bloomery only when the bloomery is broken.</summary>
    // What a player buys from a trader: the buying cart, read before the sale empties it.
    [HarmonyPatch(typeof(InventoryTrader), "TryBuySell")]
    static class TraderSale
    {
        static void Prefix(InventoryTrader __instance, out List<ItemStack> __state) =>
            __state = __instance.Api?.Side == EnumAppSide.Server
                ? Enumerable.Range(0, 4).Select(i => __instance.GetBuyingCartSlot(i).Itemstack?.Clone()).Where(s => s != null).ToList()
                : null;

        static void Postfix(IPlayer buyingPlayer, EnumTransactionResult __result, List<ItemStack> __state)
        {
            if (__result != EnumTransactionResult.Success || __state == null) return;
            foreach (var bought in __state) Credit(buyingPlayer, "trade", bought);
        }
    }

    [HarmonyPatch(typeof(BlockEntityBloomery), nameof(BlockEntityBloomery.OnBlockBroken))]
    static class Bloomery
    {
        static void Prefix(BlockEntityBloomery __instance, IPlayer byPlayer, InventoryGeneric ___bloomeryInv)
        {
            if (OnServer(__instance) && ___bloomeryInv?[2].Itemstack is { } bloom) Credit(byPlayer, "smelt", bloom);
        }
    }

    /// <summary>
    /// The method each block that can be lit implements, the game's and every mod's: firepits,
    /// forges, kilns, torches. Whatever lit it (a firestarter, a torch, another mod's own lighter),
    /// it ends in this call once the block catches.
    /// </summary>
    public static IEnumerable<MethodBase> IgniteTargets() => AccessTools.AllTypes()
        .Where(t => t.IsClass && !t.IsAbstract && !t.ContainsGenericParameters && typeof(IIgnitable).IsAssignableFrom(t))
        .Select(t => t.GetInterfaceMap(typeof(IIgnitable)))
        .SelectMany(map => map.TargetMethods.Where((m, i) => map.InterfaceMethods[i].Name == nameof(IIgnitable.OnTryIgniteBlockOver)))
        .Where(m => m.DeclaringType != null && !m.IsAbstract && m.GetMethodBody() != null)
        .Distinct();

    /// <summary>A player lit a block: an ignite task's credit, under the block's code before it caught.</summary>
    [HarmonyPatch]
    static class Ignite
    {
        static IEnumerable<MethodBase> TargetMethods() => IgniteTargets();

        // By position, since mods name the parameters as they like; the interface fixes their types.
        // Not __args: the fourth parameter is ref EnumHandling, and Harmony writes the array, filled
        // before the call, back over it. The block's PreventDefault became PassThrough, and a torch
        // went on to set a fire of its own on top of a pit kiln, which burned the kiln away (issue #2).
        static void Prefix(object __instance, EntityAgent __0, BlockPos __1, float __2, out AssetLocation __state)
        {
            __state = null;
            var (pos, seconds) = (__1, __2);
            if (__0 is not EntityPlayer { World.Side: EnumAppSide.Server } entity || pos == null) return;
            if (__instance is not IIgnitable ignitable) return;
            // A torch held to a block calls this after three seconds whether or not the block could
            // be lit (shift starts it on anything), so the block is asked first, as a firestarter
            // asks it: one already burning or with nothing to burn is no credit.
            if (ignitable.OnTryIgniteBlock(entity, pos, seconds) is not (EnumIgniteState.Ignitable or EnumIgniteState.IgniteNow)) return;
            __state = entity.World.BlockAccessor.GetBlock(pos)?.Code;
        }

        static void Postfix(EntityAgent __0, AssetLocation __state)
        {
            if (__state != null && __0 is EntityPlayer { Player: IServerPlayer player }) engine?.Report(player, "ignite", __state, 1);
        }
    }

    /// <summary>
    /// What a crop on farmland gives when a player breaks it, by hand or with a scythe: a harvest
    /// task's credit, so grain foraged from wild crops doesn't count toward farming it. The game
    /// works out a crop's drops here, while the crop still stands, and reads the farmland under it
    /// the same way to tell a farmed crop from a wild one. A break in creative asks for no drops.
    /// </summary>
    [HarmonyPatch(typeof(BlockCrop), nameof(BlockCrop.GetDrops))]
    static class Harvest
    {
        static void Postfix(IWorldAccessor world, BlockPos pos, IPlayer byPlayer, ItemStack[] __result)
        {
            if (world.Side != EnumAppSide.Server || byPlayer == null || __result == null) return;
            if (world.BlockAccessor.GetBlockEntity(pos.DownCopy()) is not BlockEntityFarmland) return;
            foreach (var drop in __result) Credit(byPlayer, "harvest", drop);
        }
    }

    /// <summary>
    /// A Toolsmith tool assembled in the hands, from a bundle of head and handle and a binding in
    /// the other hand. Toolsmith works outside the crafting grid, but its tool is the vanilla item,
    /// so it counts toward the same craft tasks. Only a finished tool replaces the bundle in its slot.
    /// </summary>
    [HarmonyPatch]
    static class ToolsmithInHand
    {
        static bool Prepare() => ToolsmithUtility != null;

        static MethodBase TargetMethod() => AccessTools.Method(ToolsmithUtility, "AssembleFullTool");

        static void Prefix(ItemSlot bundleSlot, out ItemStack __state) => __state = bundleSlot.Itemstack;

        static void Postfix(ItemSlot bundleSlot, EntityAgent byEntity, ItemStack __state)
        {
            if (bundleSlot.Itemstack != __state && byEntity is EntityPlayer { Player: { } player }) Credit(player, "craft", bundleSlot.Itemstack);
        }
    }

    /// <summary>
    /// Who is striking a Toolsmith workbench. The tool is made by a method that sees only the
    /// bench's slots and dropped on the bench, so the strike keeps the player for it.
    /// </summary>
    [HarmonyPatch]
    static class ToolsmithWorkbenchStrike
    {
        [ThreadStatic] public static IPlayer Striking;

        static bool Prepare() => ToolsmithWorkbench != null;

        static MethodBase TargetMethod() => AccessTools.Method(ToolsmithWorkbench, "AttemptToCraft");

        static void Prefix(IPlayer byPlayer) => Striking = byPlayer;

        static void Finalizer() => Striking = null;
    }

    /// <summary>A Toolsmith tool made on the workbench, for whoever struck it.</summary>
    [HarmonyPatch]
    static class ToolsmithWorkbenchTool
    {
        static bool Prepare() => ToolsmithUtility != null;

        static MethodBase TargetMethod() => AccessTools.Method(ToolsmithUtility, "TryCraftToolFromSlots");

        static void Postfix(ItemStack __result)
        {
            if (__result != null) Credit(ToolsmithWorkbenchStrike.Striking, "craft", __result);
        }
    }
}
