using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using GamesByMalcs.Melvor2.Components;
using GamesByMalcs.Melvor2.Components.Actions;
using GamesByMalcs.Melvor2.Components.MasteryGuild;
using GamesByMalcs.Melvor2.Data.Items;
using GamesByMalcs.Melvor2.Entities;

namespace ActionQueue;

/// <summary>
/// Mastery Guild based stop conditions:
///  - Next Mastery Unlock: stop when the skill's next Mastery Guild bonus (in the game's order) unlocks.
///  - Recipe Mastery Tasks: stop when every Mastery Guild task that refers to this recipe (or its
///    products) is complete.
/// </summary>
public static class MasteryStops
{
    public static MasteryGuildComponent? Guild(ActionComponent component)
        => (component.Entity as IMasteryGuildEntity)?.MasteryGuild;

    /// <summary>The first bonus whose requirements aren't met yet, or null when all are unlocked.</summary>
    public static MasteryGuildBonus? NextUnlock(MasteryGuildComponent guild)
        => guild.Bonuses.FirstOrDefault(b => !b.Requirements.AreMet);

    /// <summary>
    /// What the player sees in the guild window for an unlock: "Apprentice Runecrafter (12/15 pts)"
    /// rather than the bonus's internal name ("Runecrafting Rank 2 Mastery").
    /// </summary>
    public static string UnlockLabel(MasteryGuildComponent guild, MasteryGuildBonus bonus)
    {
        try
        {
            foreach (var c in bonus.Requirements.Conditions)
            {
                if (c is MasteryGuildRankCondition rank)
                    return $"{rank.Rank.DisplayName.Text} ({guild.CurrentPoints}/{guild.GetPointsForRank(rank.Rank)} pts)";
                if (c is MasteryGuildPointsCondition points)
                    return $"{points.Points} guild points ({guild.CurrentPoints}/{points.Points} pts)";
            }
        }
        catch (Exception) { /* fall back to the bonus name */ }
        return bonus.DisplayName.Text;
    }

    /// <summary>Mastery tasks whose goal/condition/trigger mentions this recipe or one of its products.</summary>
    public static List<ActiveMasteryGuildTask> RecipeTasks(ActionComponent component, object target)
    {
        var guild = Guild(component);
        var adapter = Adapters.For(component);
        var data = adapter?.Describe(target);
        if (guild == null || data == null) return new();

        var refs = new HashSet<object>(ReferenceEqualityComparer.Instance) { data, target };
        foreach (var item in ProductsOf(component, target, data)) refs.Add(item);

        return guild.ActiveTasks.Values
            .Where(t => Mentions(t.Task.Goal, refs, 0) || Mentions(t.Task.ConditionGoal, refs, 0) || Mentions(t.Task.TriggerGoal, refs, 0))
            .ToList();
    }

    private static IEnumerable<Item> ProductsOf(ActionComponent component, object target, object data)
    {
        // Crafting skills know their products exactly; gathering recipes are read from their data.
        var produced = component.GetType().GetMethod("GetProducedRecipeItems")?.Invoke(component, new[] { target }) as List<Item>;
        return produced ?? StopOptions.ProductItems(data);
    }

    /// <summary>Shallow reflection walk (2 levels) looking for any of the referenced objects.</summary>
    private static bool Mentions(object? value, HashSet<object> refs, int depth)
    {
        if (value == null || depth > 2) return false;
        if (refs.Contains(value)) return true;
        if (value is string || value.GetType().IsPrimitive || value is GameComponent || value is GameEntity || value is Godot.GodotObject)
            return false;
        if (value is IEnumerable seq)
        {
            int n = 0;
            foreach (var element in seq)
            {
                if (++n > 200) break;
                if (Mentions(element, refs, depth + 1)) return true;
            }
            return false;
        }
        foreach (var p in value.GetType().GetProperties(BindingFlags.Instance | BindingFlags.Public))
        {
            if (p.GetIndexParameters().Length != 0) continue;
            object? v;
            try { v = p.GetValue(value); } catch { continue; }
            if (Mentions(v, refs, depth + 1)) return true;
        }
        return false;
    }
}
