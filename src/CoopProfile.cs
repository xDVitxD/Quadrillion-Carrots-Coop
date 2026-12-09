extern alias UnityCore;

using System.Text.RegularExpressions;
using HarmonyLib;
using UnityCore::UnityEngine;

namespace QuadrillionCarrotsCoop;

internal static class CoopProfile
{
    private const int LaunchGuestExitCode = 72;
    private static string? savePath;
    private static FileStream? profileLock;

    public static string? Name { get; private set; }
    public static bool IsGuest { get; private set; }

    public static bool RelaunchAsGuest(RoomInvite invite)
    {
        if (Environment.GetEnvironmentVariable("QC_COOP_GUEST_REQUEST") is not { Length: > 0 } request)
            return false;

        using (var writer = new StreamWriter(new FileStream(request, FileMode.CreateNew, FileAccess.Write, FileShare.None)))
            writer.Write(invite.ToString());
        Application.Quit(LaunchGuestExitCode);
        return true;
    }

    public static void Configure()
    {
        var args = Environment.GetCommandLineArgs();
        var index = Array.IndexOf(args, "-qc-coop-profile");
        if (index < 0)
            return;

        try
        {
            var name = index + 1 < args.Length ? args[index + 1].ToLowerInvariant() : "";
            if (!Regex.IsMatch(name, @"\A[a-z0-9][a-z0-9-]{0,31}\z"))
                throw new ArgumentException("Invalid co-op profile name.");

            var soloPath = Application.persistentDataPath;
            var parent = string.IsNullOrEmpty(soloPath) ? null : Directory.GetParent(soloPath);
            if (parent == null)
                throw new IOException("Unity did not provide the game save directory.");

            var guest = Array.IndexOf(args, "-qc-coop-guest");
            if (guest >= 0)
            {
                if (guest + 1 >= args.Length || !Guid.TryParseExact(args[guest + 1], "N", out var nonce))
                    throw new ArgumentException("Invalid temporary guest directory.");
                savePath = CreateProfileDirectory(Path.Combine(Path.GetTempPath(), $"qc-coop-guest-{nonce:N}"));
                IsGuest = true;
            }
            else
            {
                var root = CreateProfileDirectory(Path.Combine(parent.FullName, "Quadrillion Carrots Coop"));
                savePath = CreateProfileDirectory(Path.Combine(root, "profile-" + name));
            }
            var gameSaves = Path.Combine(savePath, "Game");
            if (Directory.Exists(gameSaves) && (File.GetAttributes(gameSaves) & FileAttributes.ReparsePoint) != 0)
                throw new IOException($"Co-op saves cannot use a linked directory: {gameSaves}");

            profileLock = File.Open(Path.Combine(savePath, ".profile.lock"), FileMode.OpenOrCreate,
                FileAccess.Write, FileShare.None);

            // Install this before the game initializes its save service, for the entire process lifetime.
            var getter = AccessTools.PropertyGetter(typeof(Application), nameof(Application.persistentDataPath));
            new Harmony("quadrillioncarrots.coop.profile").Patch(getter,
                prefix: new HarmonyMethod(typeof(CoopProfile), nameof(UseCoopPath)));
            if (Application.persistentDataPath != savePath)
                throw new IOException("The game did not switch to the co-op save directory.");

            Name = name;
            CoopPlugin.Logger.LogInfo(IsGuest ? $"Temporary guest saves: {savePath}" : $"Co-op save profile '{name}': {savePath}");
        }
        catch (Exception error)
        {
            CoopPlugin.Logger.LogError($"Could not open the co-op save profile: {error}");
            // A failed co-op launch must not proceed with the solo save.
            Environment.Exit(2);
        }
    }

    private static string CreateProfileDirectory(string path)
    {
        var directory = Directory.CreateDirectory(path);
        if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException($"Co-op saves cannot use a linked directory: {path}");
        return directory.FullName;
    }

    private static bool UseCoopPath(ref string __result)
    {
        if (profileLock == null)
            return true;

        __result = savePath!;
        return false;
    }
}
