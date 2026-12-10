using System.Net.Http;
using System.Text.RegularExpressions;

namespace QuadrillionCarrotsCoop;

internal static class UpdateChecker
{
    private const string LatestReleaseUrl = "https://api.github.com/repos/xDVitxD/Quadrillion-Carrots-Coop/releases/latest";
    private static int started;
    private static string? availableVersion;

    public static string? AvailableVersion => Volatile.Read(ref availableVersion);

    public static void StartCheck(string currentVersion)
    {
        if (Interlocked.Exchange(ref started, 1) != 0)
            return;
        _ = CheckAsync(currentVersion);
    }

    private static async Task CheckAsync(string currentVersion)
    {
        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("QuadrillionCarrotsCoop-Mod");
            client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
            var json = await client.GetStringAsync(LatestReleaseUrl).ConfigureAwait(false);
            var match = Regex.Match(json, "\"tag_name\"\\s*:\\s*\"v?([0-9]+\\.[0-9]+\\.[0-9]+(?:\\.[0-9]+)?)\"");
            if (!match.Success)
                return;
            var remoteStr = match.Groups[1].Value;
            if (Version.TryParse(remoteStr, out var remote) && Version.TryParse(currentVersion, out var local) && remote > local)
            {
                Volatile.Write(ref availableVersion, remoteStr);
                CoopPlugin.Logger.LogInfo($"New mod version available: v{remoteStr} (current: v{currentVersion}). Run Update.bat to update.");
            }
        }
        catch { }
    }
}
