using System;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace ActionQueue;

/// <summary>
/// Once per game start, reads the mod's version from the code on GitHub (main branch: a push there is
/// a release) and remembers it if it is newer. Only reads a public file; sends nothing about the
/// player. Updating stays manual. Failures (offline, blocked) are silent.
/// </summary>
internal static class UpdateCheck
{
    public const string RepoUrl = "https://github.com/andreg1/melvor-2-unofficial-action-queue";
    private const string VersionFileUrl = "https://raw.githubusercontent.com/andreg1/melvor-2-unofficial-action-queue/main/ActionQueue/ModEntry.cs";

    private static int s_started;
    private static volatile string? s_newer;

    /// <summary>The newer version on GitHub, once known (null if none, not checked, or failed).</summary>
    public static string? NewerVersion => s_newer;

    public static void StartOnce()
    {
        if (System.Threading.Interlocked.Exchange(ref s_started, 1) != 0) return;
        Task.Run(async () =>
        {
            try
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
                http.DefaultRequestHeaders.UserAgent.ParseAdd("ActionQueue-mod");
                string code = await http.GetStringAsync(VersionFileUrl).ConfigureAwait(false);
                var match = Regex.Match(code, @"Version\s*=\s*""(\d+(?:\.\d+){1,3})""");
                if (!match.Success) return;
                string latest = match.Groups[1].Value;
                if (Version.TryParse(latest, out var remote) && Version.TryParse(ModEntry.Version, out var local) && remote > local)
                {
                    s_newer = latest;
                    ModEntry.Log($"Version {latest} is available ({RepoUrl}); installed: {ModEntry.Version}.");
                }
            }
            catch (Exception e) { ModEntry.Log($"Update check skipped: {e.Message}"); }
        });
    }
}
