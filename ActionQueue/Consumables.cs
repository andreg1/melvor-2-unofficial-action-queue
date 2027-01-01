using System;
using System.Collections.Generic;
using System.Linq;
using GamesByMalcs.Melvor2.Components.Actions;
using GamesByMalcs.Melvor2.Components.Toolbelt;
using GamesByMalcs.Melvor2.Components.ToolbeltEquipping;
using GamesByMalcs.Melvor2.Data.Items;
using GamesByMalcs.Melvor2.Entities.Fishing;
using GamesByMalcs.Melvor2.Entities.Hunting;

namespace ActionQueue;

/// <summary>
/// "Until X runs out" stops: the consumables a skill uses up for a bonus.
///  - Toolbelt items with "consumes on" triggers (potions, oven mitts, catalysts, scarecrows, ...), in
///    the skill's own toolbelt. The game unequips one when its count reaches 0.
///  - Fishing: the selected bait, taken from the bank.
///  - Hunting: the animal's preferred bait while "use bait" is on, taken from the bank.
/// </summary>
public static class Consumables
{
    /// <summary>ItemId of the "whichever consumable runs out first" choice.</summary>
    public const string Any = "*";

    private static ToolbeltComponent? Toolbelt(ActionComponent c) => (c.Entity as IToolbeltEntity)?.Toolbelt;

    private static bool IsConsumable(ToolbeltItem? t) => t?.Toolbelt.ConsumesOn is { Count: > 0 };

    /// <summary>Consumables equipped in the skill's toolbelt now, in slot order.</summary>
    private static List<Item> Equipped(ActionComponent c)
    {
        var result = new List<Item>();
        if (Toolbelt(c) is not { } belt) return result;
        for (int y = belt.GridRangeY.Min; y <= belt.GridRangeY.Max; y++)
            for (int x = belt.GridRangeX.Min; x <= belt.GridRangeX.Max; x++)
                if (belt.TryGetSlotAtPosition(x, y, out var slot) && IsConsumable(slot.Equipped) && slot.Quantity > 0
                    && !result.Contains(slot.Equipped!.Item))
                    result.Add(slot.Equipped!.Item);
        return result;
    }

    /// <summary>The bait this target uses from the bank (fishing's selected bait, hunting's preferred bait), or null.</summary>
    private static Item? Bait(ActionComponent c, object target)
    {
        if (c.Entity is FishingEntity fishing) return fishing.BaitComponent.SelectedBait;
        if (target is ActiveHuntingAnimal animal && animal.UseBait) return animal.Animal.PreferredBait;
        return null;
    }

    /// <summary>Everything this skill/target is using up now: toolbelt consumables, then bait.</summary>
    public static List<Item> InUse(ActionComponent c, object target)
    {
        var list = new List<Item>();
        try
        {
            list.AddRange(Equipped(c));
            if (Bait(c, target) is { } bait && c is IInventoryWalletComponent inv && inv.Inventory.GetQuantity(bait) > 0 && !list.Contains(bait))
                list.Add(bait);
        }
        catch (Exception e) { ModEntry.LogError($"Reading consumables failed: {e.Message}"); }
        return list;
    }

    /// <summary>How many of <paramref name="item"/> are left: equipped count for toolbelt items, bank count for bait.</summary>
    public static int Left(ActionComponent c, object target, Item item)
    {
        try
        {
            if (Toolbelt(c) is { } belt && item.Capabilities.TryGet<ToolbeltCapability>(out _))
                return Math.Max(0, belt.GetEquippedQuantity(item));
            if (c is IInventoryWalletComponent inv) return Math.Max(0, inv.Inventory.GetQuantity(item));
        }
        catch (Exception) { }
        return 0;
    }

    public static Item? Find(string id)
        => CombatAdapter.Game?.Data.GetDataRegistryOutput<Item>().GetAllObjects().FirstOrDefault(i => i.Id == id);

    /// <summary>
    /// Plain per-action use, from the item's data (ignores preservation): bait is one per fishing
    /// action; toolbelt items consumed on each action (or each craft) use their trigger's chance.
    /// Null when it depends on something else (XP, turns, harvests): the live rate is used then.
    /// </summary>
    public static double? PerAction(ActionComponent c, Item item, double stepsPerCraft)
    {
        if (c.Entity is FishingEntity && item.Capabilities.TryGet<FishingBaitCapability>(out _)) return 1;
        if (!item.Capabilities.TryGet<ToolbeltCapability>(out var tool) || tool.ConsumesOn is not { Count: > 0 } triggers) return null;
        double total = 0;
        foreach (var t in triggers)
        {
            string name = t.GetType().Name;
            double chance = t.Chance ?? 1;
            if (s_perAction.Contains(name)) total += chance;
            else if (name == "CreateRecipeTrigger") total += chance / Math.Max(1, stepsPerCraft);
            else return null;
        }
        return total > 0 ? total : null;
    }

    /// <summary>Triggers that fire once per action.</summary>
    private static readonly HashSet<string> s_perAction = new()
    {
        "PerformStepTrigger", "AgilityObstacleAttemptedTrigger", "ConstellationStudiedTrigger", "CookRecipeTrigger",
        "BurnRecipeTrigger", "FishRecipeTrigger", "MineRockTrigger", "ThievingActionPerformedTrigger", "DamageTreeTrigger",
    };
}
