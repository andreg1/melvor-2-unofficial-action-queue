// Minimal mod loader for Melvor Idle 2 (Godot / .NET).
//
// The patched game calls Loader.Init(main) at the very start of Main._Ready().
// Every DLL in "<game>/Mods/<ModName>/" is loaded into the same AssemblyLoadContext
// as the game assembly (so mod code sees the exact same game types), and any
// public static method named "ModInit" taking a single Main (or object) parameter is invoked.

using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using Godot;
using GamesByMalcs.Melvor2;

namespace MelvorModLoader;

public static class Loader
{
    private static bool s_initialized;

    public static string ModsDirectory { get; private set; } = "";

    public static void Init(object mainObj)
    {
        if (s_initialized) return;
        s_initialized = true;

        try
        {
            var main = (Main)mainObj;
            var gameAssembly = typeof(Main).Assembly;
            var alc = AssemblyLoadContext.GetLoadContext(gameAssembly) ?? AssemblyLoadContext.Default;
            ModsDirectory = Path.GetDirectoryName(typeof(Loader).Assembly.Location) ?? "";
            GD.Print($"[ModLoader] Mods directory: {ModsDirectory} (ALC: {alc.Name})");

            foreach (var dir in Directory.GetDirectories(ModsDirectory).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
            {
                if (File.Exists(Path.Combine(dir, "disabled")))
                {
                    GD.Print($"[ModLoader] Skipping disabled mod folder {Path.GetFileName(dir)}");
                    continue;
                }
                foreach (var dll in Directory.GetFiles(dir, "*.dll"))
                {
                    LoadMod(alc, dll, main);
                }
            }
        }
        catch (Exception e)
        {
            GD.PrintErr($"[ModLoader] Fatal error: {e}");
        }
    }

    private static void LoadMod(AssemblyLoadContext alc, string dll, Main main)
    {
        try
        {
            var asm = alc.LoadFromAssemblyPath(dll);
            int found = 0;
            foreach (var type in asm.GetExportedTypes())
            {
                var init = type.GetMethod("ModInit", BindingFlags.Public | BindingFlags.Static);
                if (init == null) continue;
                var ps = init.GetParameters();
                if (ps.Length != 1 || !ps[0].ParameterType.IsAssignableFrom(typeof(Main))) continue;
                GD.Print($"[ModLoader] Initializing {type.FullName} from {Path.GetFileName(dll)}");
                init.Invoke(null, new object[] { main });
                found++;
            }
            if (found == 0) GD.Print($"[ModLoader] {Path.GetFileName(dll)} has no ModInit entry point (library only)");
        }
        catch (Exception e)
        {
            GD.PrintErr($"[ModLoader] Failed to load {dll}: {e}");
        }
    }
}
