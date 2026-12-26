using System;
using System.IO;
using GamesByMalcs.Melvor2;
using GamesByMalcs.Melvor2.Core;
using Godot;

namespace ActionQueue;

/// <summary>Entry point called by MelvorModLoader at the start of Main._Ready().</summary>
public static class ModEntry
{
    public const string Version = "1.20.11";

    public static QueueManager Manager { get; } = new();
    public static string DataDirectory { get; private set; } = "";

    private static Main? s_main;
    private static QueueUi? s_ui;
    private static SelfTest? s_selfTest;

    public static void ModInit(Main main)
    {
        s_main = main;
        DataDirectory = Path.Combine(OS.GetUserDataDir(), "mods", "ActionQueue");
        Directory.CreateDirectory(DataDirectory);
        Estimator.Rates.Load(Path.Combine(DataDirectory, "rates.json"));
        Log($"v{Version} loaded. Data: {DataDirectory}");

        main.StateChanged += (_, e) => OnStateChanged(e.NewValue);

        // Build the overlay once the tree is idle (Main is still inside _Ready right now).
        s_ui = new QueueUi(Manager);
        s_selfTest = SelfTest.TryCreate(Manager, s_ui);
        if (s_selfTest != null) Log("Self-test enabled.");
        main.GetTree().Root.CallDeferred(Node.MethodName.AddChild, s_ui.Layer);
        main.GetTree().ProcessFrame += OnFrame;
    }

    private static IGameState? s_gameState;

    private static void OnStateChanged(IApplicationState? state)
    {
        if (state is IGameState gs)
        {
            if (!ReferenceEquals(s_gameState?.Game, gs.Game)) Manager.Unbind();
            s_gameState = gs;
            if (gs.Game.IsSaveLoaded) Manager.Bind(gs.Game);
            // Bind synchronously (Bind never touches Godot nodes) so the queue is already
            // ticking when offline progress is simulated right after the save loads.
            else gs.Game.SaveLoaded += (_, _) => Manager.Bind(gs.Game);
        }
        else
        {
            s_gameState = null;
            Manager.Unbind();
        }
    }

    private static void OnFrame()
    {
        try
        {
            // Fallback in case SaveLoaded fired before we subscribed.
            if (s_gameState is { } gs && gs.Game.IsSaveLoaded && !Manager.IsBound)
                Manager.Bind(gs.Game);

            s_ui?.Update();
            if (s_selfTest is { Finished: false } st) st.Update();
            Manager.FlushSave();
            Estimator.Rates.Flush();
        }
        catch (Exception e)
        {
            LogError($"Frame update failed: {e}");
        }
    }

    public static void Log(string message) => GD.Print($"[ActionQueue] {message}");

    public static void LogError(string message) => GD.PrintErr($"[ActionQueue] {message}");
}
