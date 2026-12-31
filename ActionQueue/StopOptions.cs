using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using GamesByMalcs.Melvor2.Components.Actions;
using GamesByMalcs.Melvor2.Components.Actions.StopOptions;
using GamesByMalcs.Melvor2.Components.ActionUntilX;
using GamesByMalcs.Melvor2.Components.CraftingAction;
using GamesByMalcs.Melvor2.Components.Experience;
using GamesByMalcs.Melvor2.Core.InventoryWalletTransactions;
using GamesByMalcs.Melvor2.Data;
using GamesByMalcs.Melvor2.Data.Currencies;
using GamesByMalcs.Melvor2.Data.Items;
using GamesByMalcs.Melvor2.Entities;

namespace ActionQueue;

/// <summary>
/// Builds the game's own "Stop Condition" options (the ones the crafting pages show) for any
/// skill/target, and saves/restores an option's settings.
///
/// - Skills with a built-in Until-X component (Artisan skills, Cooking, Herblore) get exactly the
///   list the game shows, via the component's GetStopOptionsForRecipe.
/// - Other crafting skills (e.g. Firemaking) get the same product/ingredient options built the same way.
/// - Gathering skills get Products Gained / Products Owned for the target's possible products.
/// - Every leveled skill below its cap gets Reach Level.
/// </summary>
public static class StopOptions
{
    private const BindingFlags Inst = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    public static List<IStopOption> Build(ActionComponent component, object target)
    {
        var list = new List<IStopOption>();
        try
        {
            if (target is CombatTarget combat)
            {
                list.AddRange(CombatOptions(component, combat));
                return list; // combat levels are added per combat skill above
            }
            var fromGame = FromUntilXComponent(component, target);
            if (fromGame != null) list.AddRange(fromGame);
            else if (IsCrafting(component)) list.AddRange(CraftingOptions(component, target));
            else list.AddRange(GatheringOptions(component, target));
        }
        catch (Exception e)
        {
            ModEntry.LogError($"Building stop options for {component.Entity.Id} failed: {e.Message}");
        }

        if (component.Entity is ILeveledEntity<ExperienceComponent> leveled && !leveled.Experience.IsAtLevelCap)
            list.Add(new LevelStopOption(leveled.Experience));
        return list;
    }

    private static bool IsCrafting(ActionComponent c)
    {
        for (var t = c.GetType(); t != null; t = t.BaseType)
            if (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(CraftingActionComponent<,>)) return true;
        return false;
    }

    private static List<IStopOption>? FromUntilXComponent(ActionComponent component, object target)
    {
        var provider = component.Entity.Components.Values.FirstOrDefault(c => c is IStopOptionProvider);
        if (provider == null) return null;
        var method = provider.GetType().GetMethod("GetStopOptionsForRecipe", Inst);
        if (method == null || !method.GetParameters()[0].ParameterType.IsInstanceOfType(target)) return null;
        return method.Invoke(provider, new[] { target }) as List<IStopOption>;
    }

    /// <summary>Same as ArtisanActionUntilXComponent, minus the skill-specific "Recipe Creations".</summary>
    private static IEnumerable<IStopOption> CraftingOptions(ActionComponent component, object recipe)
    {
        var type = component.GetType();
        var items = type.GetMethod("GetProducedRecipeItems")?.Invoke(component, new[] { recipe }) as List<Item> ?? new();
        var currencies = type.GetMethod("GetProducedRecipeCurrencies")?.Invoke(component, new[] { recipe }) as List<Currency> ?? new();
        if (items.Count > 0 || currencies.Count > 0)
        {
            yield return new GainProductStopOption(component, items, currencies);
            yield return new OwnProductStopOption(component, items, currencies);
        }
        if (type.GetMethod("GetRecipeCosts")?.Invoke(component, new[] { recipe }) is InventoryWalletTransaction costs)
        {
            var costItems = costs.Items.Removals.Select(x => x.Item).ToList();
            var costCurrencies = costs.Currencies.TotalCurrency.Keys.ToList();
            if (costItems.Count > 0 || costCurrencies.Count > 0)
            {
                yield return new SpendIngredientStopOption(component, costItems, costCurrencies);
                yield return new IngredientsRemainingStopOption(component, costItems, costCurrencies);
            }
        }
    }

    private static IEnumerable<IStopOption> GatheringOptions(ActionComponent component, object target)
    {
        var adapter = Adapters.For(component);
        var data = adapter?.Describe(target);
        if (data == null) yield break;
        var items = ProductItems(data);
        if (items.Count == 0) yield break;
        yield return new GainProductStopOption(component, items, Array.Empty<Currency>());
        yield return new OwnProductStopOption(component, items, Array.Empty<Currency>());
    }

    /// <summary>
    /// Collects the items a gathering recipe can give: "Product" first, then products/drop tables.
    /// Walks public properties up to two levels deep; skips inputs such as bait.
    /// </summary>
    public static List<Item> ProductItems(object data)
    {
        var result = new List<Item>();
        void Add(Item? item) { if (item != null && !result.Contains(item)) result.Add(item); }

        void Visit(object? value, int depth)
        {
            switch (value)
            {
                case null: return;
                case Item item: Add(item); return;
                case string: return;
                case IEnumerable seq when depth < 2:
                    foreach (var element in seq) Visit(element, depth + 1);
                    return;
            }
            var itemProp = value.GetType().GetProperty("Item", BindingFlags.Instance | BindingFlags.Public);
            if (itemProp != null && typeof(Item).IsAssignableFrom(itemProp.PropertyType))
                Add(itemProp.GetValue(value) as Item);
        }

        var props = data.GetType().GetProperties(BindingFlags.Instance | BindingFlags.Public)
            .Where(p => p.GetIndexParameters().Length == 0)
            .Where(p => !p.Name.Contains("Bait") && !p.Name.Contains("Cost") && !p.Name.Contains("Ingredient") && !p.Name.Contains("Requirement"))
            .OrderBy(p => p.Name == "Product" ? 0 : 1);
        foreach (var p in props)
        {
            bool relevant = typeof(Item).IsAssignableFrom(p.PropertyType)
                            || p.Name.Contains("Product") || p.Name.Contains("Drop") || p.Name.EndsWith("Item");
            if (!relevant) continue;
            try { Visit(p.GetValue(data), 0); } catch { /* ignore odd properties */ }
        }
        return result;
    }

    // ------------------------------------------------------------------ combat

    /// <summary>Combat skills offered as "Reach Level" stops, in the game's order (entity class names).</summary>
    private static readonly string[] s_combatSkills =
        { "AttackEntity", "StrengthEntity", "DefenceEntity", "HitpointsEntity", "RangedEntity", "MagicEntity", "PrayerEntity", "SlayerEntity" };

    /// <summary>Level stops built for a combat skill: their key (with the skill) and the skill's name.</summary>
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<LevelStopOption, Tuple<string, string>> s_skillLevels = new();

    /// <summary>Drops gained / owned (the enemy's or dungeon's loot), then Reach Level for each combat skill.</summary>
    private static IEnumerable<IStopOption> CombatOptions(ActionComponent component, CombatTarget target)
    {
        var items = CombatDropItems(target);
        if (items.Count > 0)
        {
            // Drops are added through the combat entity's Loot component, whose inventory raises its own
            // ItemAdded events; the combat action's inventory never sees them, so "gained" must watch Loot.
            IInventoryWalletComponent gains = (component.Entity as GamesByMalcs.Melvor2.Entities.Combat.CombatEntity)?.Loot ?? (IInventoryWalletComponent)component;
            yield return new GainProductStopOption(gains, items, Array.Empty<Currency>());
            yield return new OwnProductStopOption(component, items, Array.Empty<Currency>());
        }
        var entities = CombatAdapter.Game?.Entities.GetAllObjects().ToList() ?? new();
        foreach (var typeName in s_combatSkills)
        {
            if (entities.FirstOrDefault(e => e.GetType().Name == typeName) is not { } entity) continue;
            if (entity is not ILeveledEntity<ExperienceComponent> leveled || leveled.Experience.IsAtLevelCap) continue;
            var option = new LevelStopOption(leveled.Experience);
            s_skillLevels.AddOrUpdate(option, Tuple.Create($"LevelStopOption:{entity.Id}", entity.DisplayName.Text));
            yield return option;
        }
    }

    /// <summary>Items a combat target can drop: fixed drops and drop tables (dungeons: rewards and every enemy's loot).</summary>
    private static List<Item> CombatDropItems(CombatTarget target)
    {
        var result = new List<Item>();
        void Add(Item? item) { if (item != null && !result.Contains(item)) result.Add(item); }
        void FromDrops(GamesByMalcs.Melvor2.Components.CombatLoot.CombatDrops? drops)
        {
            if (drops == null) return;
            foreach (var fixedItem in drops.FixedItems) Add(fixedItem.Item);
            foreach (var table in drops.ItemTables)
                foreach (var drop in table.Table) Add(drop.Item);
        }
        try
        {
            switch (target.Kind)
            {
                case CombatKind.Monster:
                    FromDrops(target.Enemy!.Drops);
                    break;
                case CombatKind.Dungeon:
                    FromDrops(target.Dungeon!.Rewards);
                    foreach (var group in target.Dungeon.Enemies)
                        foreach (var weighted in group.Enemies) FromDrops(weighted.Enemy.Drops);
                    break;
                case CombatKind.Slayer:
                    // Every monster the master can give, so the stop still fits after the task changes.
                    foreach (var enemy in CombatAdapter.MasterEnemies(target.Master!))
                        if (CombatAdapter.CanBeTask(target.Master!, enemy)) FromDrops(enemy.Drops);
                    break;
            }
        }
        catch (Exception e) { ModEntry.LogError($"Reading combat drops failed: {e.Message}"); }
        return result;
    }

    // ------------------------------------------------------------------ settings round-trip

    /// <summary>Saved id of an option: its class name (combat level stops add the skill).</summary>
    public static string TypeKey(IStopOption option)
        => option is LevelStopOption l && s_skillLevels.TryGetValue(l, out var skill) ? skill.Item1 : option.GetType().Name;

    /// <summary>Name for the stop list: the game's, with the skill for combat level stops ("Reach Attack Level").</summary>
    public static string Label(IStopOption option)
        => option is LevelStopOption l && s_skillLevels.TryGetValue(l, out var skill)
            ? $"Reach {skill.Item2} Level"
            : option.DisplayName.Text;

    /// <summary>Reads the user's settings out of an option: (amount, item/currency id).</summary>
    public static (double amount, string? itemId) Extract(IStopOption option)
    {
        double amount = option switch
        {
            BaseRecipeCreationsStopOption r => r.Count,
            LevelStopOption l => l.Level,
            ItemCurrencyQuantityStopOption q => q.Quantity,
            _ => ReadInt(option, "Count") ?? ReadInt(option, "Quantity") ?? ReadInt(option, "Level") ?? 0,
        };
        string? itemId = option is ItemCurrencyQuantityStopOption sel
            ? (sel.IsItemSelected ? sel.SelectedItem.Id : sel.SelectedCurrency.Id)
            : null;
        return (amount, itemId);
    }

    /// <summary>Writes saved settings into a freshly built option. Returns false if they don't fit.</summary>
    public static bool Apply(IStopOption option, double amount, string? itemId)
    {
        try
        {
            int n = (int)Math.Round(amount);
            switch (option)
            {
                case BaseRecipeCreationsStopOption r: r.Count = Math.Max(1, n); break;
                case LevelStopOption l: l.Level = Math.Max(2, n); break;
                case ItemCurrencyQuantityStopOption q:
                    if (itemId != null)
                    {
                        int idx = q.AvailableItems.ToList().FindIndex(i => i.Id == itemId);
                        if (idx < 0)
                        {
                            int c = q.AvailableCurrencies.ToList().FindIndex(x => x.Id == itemId);
                            if (c < 0) return false;
                            idx = q.AvailableItems.Count + c;
                        }
                        q.SelectedItemIndex = idx;
                    }
                    q.Quantity = Math.Max(0, n);
                    break;
                default:
                    var prop = option.GetType().GetProperty("Count") ?? option.GetType().GetProperty("Quantity") ?? option.GetType().GetProperty("Level");
                    prop?.SetValue(option, n);
                    break;
            }
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>Short text such as "Products Owned: 50,000 Water Rune". Main thread only.</summary>
    public static string Describe(IStopOption option)
    {
        string name = option.DisplayName.Text;
        switch (option)
        {
            case BaseRecipeCreationsStopOption r:
                return $"{name}: {r.Count:N0}";
            case LevelStopOption l:
                return $"{Label(l)} {l.Level}";
            case ItemCurrencyQuantityStopOption q:
                string what = q.IsItemSelected ? NameOf(q.SelectedItem) : NameOf(q.SelectedCurrency);
                return $"{name}: {q.Quantity:N0} {what}";
            default:
                return name;
        }
    }

    private static string NameOf(object o) => (o as INamedObject)?.DisplayName.Text ?? (o as INamespacedObject)?.Id ?? o.ToString() ?? "?";

    private static int? ReadInt(object o, string prop) => o.GetType().GetProperty(prop)?.GetValue(o) as int?;
}
