using System;
using System.Diagnostics;

namespace Flarial.Runtime.Linux.Launch;

/// <summary>
/// Detects a game process that outlived its window (Wine sometimes never exits after the window is closed). Read-only: asks the X server
/// (xprop, XWayland on Wayland) which windows carry _NET_WM_PID == the game pid. No xprop / no X server = unknown = never "hung".
/// </summary>
static class GameWatch
{
    static readonly TimeSpan Gone = TimeSpan.FromSeconds(5);
    static readonly object s_lock = new();
    static uint s_pid; static bool s_seen; static DateTime? s_noWindowSince, s_checked;

    static string? Xprop(params string[] args)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo("xprop", args) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false })!;
            var output = p.StandardOutput.ReadToEndAsync();
            var drained = System.Threading.Tasks.Task.WhenAll(output, p.StandardError.ReadToEndAsync(), p.WaitForExitAsync());
            if (!drained.Wait(2000)) { try { p.Kill(true); } catch { } return null; }
            return p.ExitCode == 0 ? output.Result : null;
        }
        catch { return null; }
    }

    internal static bool? HasWindow(uint pid)
    {
        if (Xprop("-root", "_NET_CLIENT_LIST") is not { } list) return null;
        var marker = list.IndexOf('#');
        if (marker < 0) return null;
        var unknown = false;
        foreach (var w in list[(marker + 1)..].Split([',', ' ', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (!w.StartsWith("0x", StringComparison.OrdinalIgnoreCase) || Xprop("-id", w, "_NET_WM_PID") is not { } s) return null;
            var separator = s.IndexOf('=');
            if (separator < 0 || !uint.TryParse(s.AsSpan(separator + 1), out var owner)) unknown = true;
            else if (owner == pid) return true;
        }
        return unknown ? null : false;
    }

    public static bool Hung(uint pid)
    {
        if (ReadyGate.Waiting) return false;
        lock (s_lock)
        {
            var now = DateTime.UtcNow;
            if (s_pid != pid) { s_pid = pid; s_seen = false; s_noWindowSince = null; s_checked = null; }
            if (s_checked is { } c && now - c < TimeSpan.FromSeconds(1.5)) return Verdict(now);
            s_checked = now;
            switch (HasWindow(pid))
            {
                case true: s_seen = true; s_noWindowSince = null; break;
                case false: s_noWindowSince ??= now; break;
                default: s_noWindowSince = null; break; // cannot query
            }
            return Verdict(now);
        }
    }

    static bool Verdict(DateTime now) => s_seen && s_noWindowSince is { } since && now - since >= Gone;
}
