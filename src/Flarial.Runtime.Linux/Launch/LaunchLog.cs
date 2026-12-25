using System;
using System.Diagnostics;
using System.IO;

namespace Flarial.Runtime.Linux.Launch;

/// <summary>logs/launch.log: one line per launch phase with an ISO timestamp, ms since the click and ms since the previous phase.</summary>
static class LaunchLog
{
    static readonly object s_lock = new();
    static readonly Stopwatch s_clock = new();
    static long s_prev;

    /// <summary>Length of minecraft.log when this launch started: readiness is searched only after it.</summary>
    public static long GameLogOffset { get; set; } = -1;

    /// <summary>Where Proton writes this launch's game output instead of minecraft.log (diagnostics), or null. Proton recreates the file for every launch.</summary>
    public static string? ProtonLog { get; set; }

    static long s_beganTicks;

    public static void Begin(string what)
    {
        lock (s_lock) { s_clock.Restart(); s_prev = 0; s_beganTicks = Environment.TickCount64; Write($"---- {what}"); }
    }

    /// <summary>The UI began this launch at the click (a few seconds ago): continue its clock instead of restarting it. Consumed once.</summary>
    public static bool TakeFresh()
    {
        lock (s_lock)
        {
            var fresh = s_beganTicks != 0 && Environment.TickCount64 - s_beganTicks < 30_000;
            s_beganTicks = 0;
            return fresh;
        }
    }

    public static void Phase(string name)
    {
        lock (s_lock)
        {
            var now = s_clock.ElapsedMilliseconds;
            Write($"+{now,6} ms  (+{now - s_prev,5})  {name}");
            s_prev = now;
        }
    }

    /// <summary>A free-form decision line (no phase timing).</summary>
    public static void Note(string text) { lock (s_lock) Write("              " + text); }

    /// <summary>Times an async step.</summary>
    public static async System.Threading.Tasks.Task<T> Time<T>(string name, System.Threading.Tasks.Task<T> t) { try { return await t; } finally { Phase(name); } }
    public static async System.Threading.Tasks.Task Time(string name, System.Threading.Tasks.Task t) { try { await t; } finally { Phase(name); } }

    static void Write(string line)
    {
        try
        {
            Directory.CreateDirectory(Paths.Logs);
            File.AppendAllText(Path.Combine(Paths.Logs, "launch.log"), $"{DateTime.Now:yyyy-MM-ddTHH:mm:ss.fff} {line}\n");
        }
        catch { }
    }
}
