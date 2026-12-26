using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using GamesByMalcs.Melvor2.Components.Actions;
using GamesByMalcs.Melvor2.Components.CraftingAction;
using GamesByMalcs.Melvor2.Data;
using GamesByMalcs.Melvor2.Entities.Agility;
using GamesByMalcs.Melvor2.Entities.Astrology;
using GamesByMalcs.Melvor2.Entities.Fishing;
using GamesByMalcs.Melvor2.Entities.Hunting;
using GamesByMalcs.Melvor2.Entities.Mining;
using GamesByMalcs.Melvor2.Entities.Thieving;
using GamesByMalcs.Melvor2.Entities.Woodcutting;

namespace ActionQueue;

/// <summary>
/// Knows how to capture, persist, resolve and (re)start the action of one kind of skill component.
/// "Target" is the skill-specific runtime object (a tree, a rock, an active recipe, ...).
/// </summary>
public interface IActionAdapter
{
    bool Handles(ActionComponent component);

    /// <summary>The target the component is currently performing, or null.</summary>
    object? GetActiveTarget(ActionComponent component);

    /// <summary>A stable string key used to save the target (namespaced data ids).</summary>
    string GetKey(object target);

    object? FindTarget(ActionComponent component, string key);

    /// <summary>Every target this component offers (used by the self-test).</summary>
    IEnumerable<object> AllTargets(ActionComponent component);

    /// <summary>Data object used for the label and icon.</summary>
    IDescribedObject? Describe(object target);

    /// <summary>Display name of the target.</summary>
    string Name(object target) => Describe(target)?.DisplayName.Text ?? GetKey(target);

    /// <summary>Starts (or switches to) the target. Must not toggle it off if it is already running.</summary>
    void Start(ActionComponent component, object target);

    /// <summary>Whether the (started) component is performing this target. Default: same object as the active target.</summary>
    bool IsActive(ActionComponent component, object target) => ReferenceEquals(GetActiveTarget(component), target);

    /// <summary>Hidden/locked state when the target's data doesn't carry it itself (null = read the data's requirements).</summary>
    Adapters.Availability? AvailabilityOf(object target) => null;

    /// <summary>Called every queue tick while this target's entry is the current one (e.g. follow a new slayer task).</summary>
    void Maintain(ActionComponent component, object target) { }

    /// <summary>What the "count" stop counts, for the stop list ("Actions Performed", "Kills"...).</summary>
    string CountLabel(object target) => "Actions Performed";

    /// <summary>Plural noun for the counter in the queue ("actions", "kills"...).</summary>
    string CountNoun(object target) => "actions";
}

public static class Adapters
{
    public static readonly IActionAdapter[] All =
    {
        new WoodcuttingAdapter(),
        new MiningAdapter(),
        new FishingAdapter(),
        new ThievingAdapter(),
        new AgilityAdapter(),
        new HuntingAdapter(),
        new AstrologyAdapter(),
        new CraftingAdapter(), // Smithing/Fletching/Crafting/... + Cooking, Firemaking, Herblore
        new CombatAdapter(),   // monsters, dungeons, slayer tasks
    };

    public static IActionAdapter? For(ActionComponent component) => All.FirstOrDefault(a => a.Handles(component));

    public enum Availability { Hidden, Locked, Unlocked }

    private static readonly Dictionary<(Type, string), PropertyInfo?> s_props = new();

    /// <summary>
    /// Reads the target data's "DisplayRequirements" (game hides the target when unmet, so we do too)
    /// and "Requirements" (locked when unmet). Every skill's recipe data follows this convention.
    /// </summary>
    public static Availability GetAvailability(IActionAdapter adapter, object target)
    {
        if (adapter.AvailabilityOf(target) is { } own) return own;
        var data = adapter.Describe(target);
        if (data == null) return Availability.Unlocked;
        if (Condition(data, "DisplayRequirements") == false) return Availability.Hidden;
        return Condition(data, "Requirements") == false ? Availability.Locked : Availability.Unlocked;
    }

    private static bool? Condition(object data, string property)
    {
        PropertyInfo? prop;
        lock (s_props)
        {
            var key = (data.GetType(), property);
            if (!s_props.TryGetValue(key, out prop))
                s_props[key] = prop = data.GetType().GetProperty(property, BindingFlags.Public | BindingFlags.Instance);
        }
        return prop?.GetValue(data) is GamesByMalcs.Melvor2.Conditions.ConditionGroup group ? group.AreMet : null;
    }

    /// <summary>True when the component is started and performing exactly this target.</summary>
    public static bool IsRunning(IActionAdapter adapter, ActionComponent component, object target)
        => component.IsStarted && adapter.IsActive(component, target);
}

internal sealed class WoodcuttingAdapter : IActionAdapter
{
    public bool Handles(ActionComponent c) => c is WoodcuttingActionComponent;
    public object? GetActiveTarget(ActionComponent c) => ((WoodcuttingActionComponent)c).CuttingTree;
    public string GetKey(object t) => ((WoodcuttingTree)t).Recipe.Id;
    public object? FindTarget(ActionComponent c, string key)
        => ((WoodcuttingActionComponent)c).Trees.Values.FirstOrDefault(t => t.Recipe.Id == key);
    public IDescribedObject? Describe(object t) => ((WoodcuttingTree)t).Recipe;
    public IEnumerable<object> AllTargets(ActionComponent c) => ((WoodcuttingActionComponent)c).Trees.Values;
    public void Start(ActionComponent c, object t) => ((WoodcuttingActionComponent)c).SelectTree((WoodcuttingTree)t);
}

internal sealed class MiningAdapter : IActionAdapter
{
    public bool Handles(ActionComponent c) => c is MiningActionComponent;
    public object? GetActiveTarget(ActionComponent c) => ((MiningActionComponent)c).CurrentRock;
    public string GetKey(object t) => ((MiningRock)t).Recipe.Id;
    public object? FindTarget(ActionComponent c, string key)
        => ((MiningActionComponent)c).Rocks.Values.FirstOrDefault(r => r.Recipe.Id == key);
    public IDescribedObject? Describe(object t) => ((MiningRock)t).Recipe;
    public IEnumerable<object> AllTargets(ActionComponent c) => ((MiningActionComponent)c).Rocks.Values;
    public void Start(ActionComponent c, object t) => ((MiningActionComponent)c).SelectRock((MiningRock)t);
}

internal sealed class FishingAdapter : IActionAdapter
{
    public bool Handles(ActionComponent c) => c is FishingActionComponent;
    public object? GetActiveTarget(ActionComponent c) => ((FishingActionComponent)c).CurrentRecipe;
    public string GetKey(object t) => ((ActiveFishingRecipe)t).Recipe.Id;
    public object? FindTarget(ActionComponent c, string key)
        => ((FishingActionComponent)c).Recipes.Values.FirstOrDefault(r => r.Recipe.Id == key);
    public IDescribedObject? Describe(object t) => ((ActiveFishingRecipe)t).Recipe;
    public IEnumerable<object> AllTargets(ActionComponent c) => ((FishingActionComponent)c).Recipes.Values;
    public void Start(ActionComponent c, object t)
    {
        var fishing = (FishingActionComponent)c;
        var recipe = (ActiveFishingRecipe)t;
        fishing.SetCurrentLocation(recipe.ActiveLocation);
        fishing.SelectRecipe(recipe);
    }
}

internal sealed class ThievingAdapter : IActionAdapter
{
    public bool Handles(ActionComponent c) => c is ThievingActionComponent;
    public object? GetActiveTarget(ActionComponent c) => ((ThievingActionComponent)c).CurrentRecipe;
    public string GetKey(object t) => ((ActiveThievingRecipe)t).Recipe.Id;
    public object? FindTarget(ActionComponent c, string key)
        => ((ThievingActionComponent)c).ActiveRecipes.Values.FirstOrDefault(r => r.Recipe.Id == key);
    public IDescribedObject? Describe(object t) => ((ActiveThievingRecipe)t).Recipe;
    public IEnumerable<object> AllTargets(ActionComponent c) => ((ThievingActionComponent)c).ActiveRecipes.Values;
    public void Start(ActionComponent c, object t)
        => ((ThievingActionComponent)c).TryStartActiveRecipe((ActiveThievingRecipe)t);
}

internal sealed class AgilityAdapter : IActionAdapter
{
    public bool Handles(ActionComponent c) => c is AgilityActionComponent;
    public object? GetActiveTarget(ActionComponent c) => ((AgilityActionComponent)c).CurrentPath;
    public string GetKey(object t)
    {
        var path = (ActiveAgilityCoursePath)t;
        return path.Course.Course.Id + "|" + path.Path.Id;
    }
    public object? FindTarget(ActionComponent c, string key)
    {
        var parts = key.Split('|');
        if (parts.Length != 2) return null;
        var course = ((AgilityActionComponent)c).Courses.Values.FirstOrDefault(x => x.Course.Id == parts[0]);
        return course?.ActivePaths.Values.FirstOrDefault(p => p.Path.Id == parts[1]);
    }
    public IDescribedObject? Describe(object t) => ((ActiveAgilityCoursePath)t).Course.Course as IDescribedObject;
    public string Name(object t)
    {
        var path = (ActiveAgilityCoursePath)t;
        string course = Describe(t)?.DisplayName.Text ?? path.Course.Course.Id;
        return path.Course.ActivePaths.Count > 1 ? $"{course} ({path.Path.DisplayName.Text})" : course;
    }
    public IEnumerable<object> AllTargets(ActionComponent c) => ((AgilityActionComponent)c).Courses.Values.SelectMany(x => x.ActivePaths.Values);
    public void Start(ActionComponent c, object t)
    {
        var path = (ActiveAgilityCoursePath)t;
        path.Course.SelectPath(path);
        ((AgilityActionComponent)c).SelectCourse(path.Course);
    }
}

internal sealed class HuntingAdapter : IActionAdapter
{
    public bool Handles(ActionComponent c) => c is HuntingActionComponent;
    public object? GetActiveTarget(ActionComponent c) => ((HuntingActionComponent)c).CurrentAnimal;
    public string GetKey(object t) => ((ActiveHuntingAnimal)t).Animal.Id;
    public object? FindTarget(ActionComponent c, string key)
        => ((HuntingActionComponent)c).Animals.Values.FirstOrDefault(a => a.Animal.Id == key);
    public IDescribedObject? Describe(object t) => ((ActiveHuntingAnimal)t).Animal as IDescribedObject;
    public IEnumerable<object> AllTargets(ActionComponent c) => ((HuntingActionComponent)c).Animals.Values;
    public void Start(ActionComponent c, object t)
    {
        var hunting = (HuntingActionComponent)c;
        var animal = (ActiveHuntingAnimal)t;
        hunting.SelectLocation(animal.Location);
        hunting.SelectAnimal(animal);
        hunting.StartTracking();
    }
}

internal sealed class AstrologyAdapter : IActionAdapter
{
    public bool Handles(ActionComponent c) => c is AstrologyActionComponent;
    public object? GetActiveTarget(ActionComponent c) => ((AstrologyActionComponent)c).StudiedConstellation;
    public string GetKey(object t) => ((ActiveAstrologyConstellation)t).Constellation.Id;
    public object? FindTarget(ActionComponent c, string key)
        => ((AstrologyActionComponent)c).ActiveConstellations.Values.FirstOrDefault(x => x.Constellation.Id == key);
    public IDescribedObject? Describe(object t) => ((ActiveAstrologyConstellation)t).Constellation as IDescribedObject;
    public IEnumerable<object> AllTargets(ActionComponent c) => ((AstrologyActionComponent)c).ActiveConstellations.Values;
    public void Start(ActionComponent c, object t)
        => ((AstrologyActionComponent)c).StudyConstellation((ActiveAstrologyConstellation)t);
}

/// <summary>
/// Handles every CraftingActionComponent&lt;TRecipe, TActiveRecipe&gt; subclass via reflection,
/// since the generic arguments differ per skill.
/// </summary>
internal sealed class CraftingAdapter : IActionAdapter
{
    private const BindingFlags Pub = BindingFlags.Public | BindingFlags.Instance;

    public bool Handles(ActionComponent c) => FindCraftingBase(c.GetType()) != null;

    private static Type? FindCraftingBase(Type? t)
    {
        for (; t != null; t = t.BaseType)
            if (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(CraftingActionComponent<,>))
                return t;
        return null;
    }

    public object? GetActiveTarget(ActionComponent c) => c.GetType().GetProperty("CreatingRecipe", Pub)?.GetValue(c);

    public string GetKey(object t) => ((IActiveCraftingRecipe)t).Recipe.Id;

    public object? FindTarget(ActionComponent c, string key)
    {
        var dict = c.GetType().GetProperty("ActiveRecipes", Pub)?.GetValue(c) as IDictionary;
        if (dict == null) return null;
        foreach (var v in dict.Values)
            if (v is IActiveCraftingRecipe r && r.Recipe.Id == key) return v;
        return null;
    }

    public IDescribedObject? Describe(object t) => ((IActiveCraftingRecipe)t).Recipe;
    public IEnumerable<object> AllTargets(ActionComponent c)
        => (c.GetType().GetProperty("ActiveRecipes", Pub)?.GetValue(c) as IDictionary)?.Values.Cast<object>() ?? Enumerable.Empty<object>();

    public void Start(ActionComponent c, object t)
    {
        var type = c.GetType();
        var select = type.GetMethods(Pub).First(m => m.Name == "SelectRecipe" && m.GetParameters().Length == 1);
        select.Invoke(c, new[] { t });
        var start = type.GetMethod("StartCreating", Pub, Type.EmptyTypes)!;
        start.Invoke(c, null);
    }
}
