using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace ActionQueue;

/// <summary>A named queue the player saved for later.</summary>
public sealed class NamedQueue
{
    public string Name { get; set; } = "";
    public bool Loop { get; set; }
    public DateTime SavedAtUtc { get; set; }
    public List<SavedEntry> Entries { get; set; } = new();
}

/// <summary>
/// Saved queues, kept in saved_queues.json in the mod's data folder and shared by all characters
/// (entity/recipe ids are the same in every save; entries a character can't do yet are skipped).
/// </summary>
internal static class SavedQueues
{
    private sealed class Data
    {
        public int Version { get; set; } = 1;
        public List<NamedQueue> Queues { get; set; } = new();
    }

    private static readonly JsonSerializerOptions s_json = new() { WriteIndented = true };
    private static readonly object s_lock = new();
    private static Data? s_data;
    /// <summary>Set when the file couldn't be read or set aside: never overwrite it then.</summary>
    private static bool s_blocked;

    private static string FilePath => Path.Combine(ModEntry.DataDirectory, "saved_queues.json");

    private static Data Loaded()
    {
        if (s_data != null) return s_data;
        try
        {
            if (File.Exists(FilePath)) s_data = JsonSerializer.Deserialize<Data>(File.ReadAllText(FilePath));
        }
        catch (Exception e)
        {
            // Keep the unreadable file rather than overwriting the player's saved queues.
            string kept = $"{FilePath}.unreadable-{DateTime.Now:yyyyMMdd-HHmmss}";
            try
            {
                File.Move(FilePath, kept);
                ModEntry.LogError($"Could not read {FilePath}: {e.Message}. Kept it as {kept}.");
            }
            catch (Exception moveError)
            {
                // Couldn't set it aside (locked?): leave it alone and refuse to write over it.
                s_blocked = true;
                ModEntry.LogError($"Could not read {FilePath}: {e.Message}, nor move it ({moveError.Message}). Saved queues are read-only until it is fixed.");
            }
        }
        return s_data ??= new Data();
    }

    private static bool Write()
    {
        if (s_blocked) return false;
        try
        {
            Directory.CreateDirectory(ModEntry.DataDirectory);
            string temp = FilePath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(Loaded(), s_json));
            File.Move(temp, FilePath, overwrite: true);
            return true;
        }
        catch (Exception e) { ModEntry.LogError($"Could not write {FilePath}: {e.Message}"); return false; }
    }

    /// <summary>Names, most recently saved first.</summary>
    public static List<string> Names()
    {
        lock (s_lock) return Loaded().Queues.OrderByDescending(q => q.SavedAtUtc).Select(q => q.Name).ToList();
    }

    public static NamedQueue? Get(string name)
    {
        lock (s_lock) return Loaded().Queues.FirstOrDefault(q => Same(q.Name, name));
    }

    /// <summary>Saves (or replaces) a queue: true if one with that name was replaced, null if it couldn't be written.</summary>
    public static bool? Put(NamedQueue queue)
    {
        lock (s_lock)
        {
            var list = Loaded().Queues;
            var before = list.ToList();
            int replaced = list.RemoveAll(q => Same(q.Name, queue.Name));
            list.Add(queue);
            if (Write()) return replaced > 0;
            list.Clear(); list.AddRange(before); // keep memory in step with the file
            return null;
        }
    }

    /// <summary>True if deleted, false if there was none, null if the file couldn't be written.</summary>
    public static bool? Delete(string name)
    {
        lock (s_lock)
        {
            var list = Loaded().Queues;
            var before = list.ToList();
            if (list.RemoveAll(q => Same(q.Name, name)) == 0) return false;
            if (Write()) return true;
            list.Clear(); list.AddRange(before);
            return null;
        }
    }

    private static bool Same(string a, string b) => string.Equals(a.Trim(), b.Trim(), StringComparison.CurrentCultureIgnoreCase);
}
