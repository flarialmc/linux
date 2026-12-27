using System;
using System.IO;

namespace Flarial.Runtime.Linux.Launch;

/// <summary>
/// Minecraft saves options.txt by emptying it and writing the whole file back. A game that dies during that save leaves the file cut off, and every
/// setting past the cut (graphics mode, tutorial, key mappings; all of them if nothing was written yet) loads as its default the next time.
/// The save is the game's, so keep a copy of the last complete file and put it back when the game left an incomplete one.
/// </summary>
static class GameOptions
{
    const string BackupSuffix = ".flarial-backup";

    /// <summary>Call before every launch, only while no game is running: it could still be saving. Never stops a launch.</summary>
    public static void Protect()
    {
        try
        {
            var users = Path.Combine(GameContent.DataDirectory, "Users");
            if (!Directory.Exists(users)) return;
            // one settings file per signed-in account, plus Shared for playing signed out
            foreach (var user in Directory.EnumerateDirectories(users))
            {
                var options = Path.Combine(user, "games", "com.mojang", "minecraftpe", "options.txt");
                if (!File.Exists(options)) continue;
                try { ProtectFile(options); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { LaunchLog.Phase("options.txt could not be protected: " + e.Message); }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { LaunchLog.Phase("options.txt could not be protected: " + e.Message); }
    }

    static void ProtectFile(string options)
    {
        var backup = options + BackupSuffix;
        var current = File.ReadAllBytes(options);
        if (Complete(current)) { Replace(backup, current); return; }
        if (File.Exists(backup) && File.ReadAllBytes(backup) is var saved && Complete(saved))
        {
            Replace(options, saved);
            LaunchLog.Phase($"options.txt was cut off at {current.Length} bytes during a save: restored the settings from before the last launch");
        }
        else LaunchLog.Phase($"options.txt was cut off at {current.Length} bytes during a save, and there is no copy to restore");
    }

    /// <summary>The game ends every line it writes, so a file that is empty or stops inside a line is an unfinished save.</summary>
    static bool Complete(byte[] options) => options is [.., (byte)'\n'];

    /// <summary>Through a rename, so that this write can never be the one that leaves half a file.</summary>
    static void Replace(string path, byte[] data)
    {
        var tmp = path + ".tmp";
        File.WriteAllBytes(tmp, data);
        File.Move(tmp, path, true);
    }
}
