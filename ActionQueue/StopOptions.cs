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

    // ------------------------------------------------------------------ settings round-trip

    public static string TypeKey(IStopOption option) => option.GetType().Name;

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
                return $"{name} {l.Level}";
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
