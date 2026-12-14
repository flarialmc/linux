using System.Text.Json.Nodes;

namespace Flarial.Runtime.Linux;

/// <summary>Optional advanced settings from Root/settings.json (no UI): {"inject_wait":"menu","inject_delay":120,"inject_settle_ms":0,"custom_env":"K=V K=V","ray_tracing":false,"diagnostics":false,"block_wine_gameinput":true}.</summary>
static class Settings
{
    static T Read<T>(string key, T fallback) =>
        Json.ReadObject(Paths.Settings)[key] is JsonValue v && v.TryGetValue<T>(out var value) ? value : fallback;

    /// <summary>The most we wait after a launch for the game to be ready (0 = never wait).</summary>
    public static int InjectDelaySeconds => Read("inject_delay", 120) is >= 0 and <= 3600 and var seconds ? seconds : 120;
    /// <summary>Extra wait after the ready signal.</summary>
    public static int InjectSettleMs => Read("inject_settle_ms", 0) is >= 0 and <= 3600000 and var ms ? ms : 0;
    /// <summary>"menu" (default, as the Windows launcher: menu_load_lock deleted), "swapchain" (first real vkd3d swapchain) or "none" (as soon as the process exists).</summary>
    public static string InjectWait => Read("inject_wait", "menu");
    public static string CustomEnv => Read("custom_env", "");
    public static bool RayTracing => Read("ray_tracing", false);
    /// <summary>Default true: disable Wine's builtin gameinput.dll in the game process. The client's SDL/GameInput loader otherwise creates a WineGDK DirectInput mouse bound to the foreground window, which steals the game's raw input when injected while the game is focused. The game itself uses the native GameInputRedist.dll.</summary>
    public static bool BlockWineGameInput => Read("block_wine_gameinput", true);
    public static bool Diagnostics => Read("diagnostics", false);
}
