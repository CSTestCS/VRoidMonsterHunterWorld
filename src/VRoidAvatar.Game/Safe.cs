using SharpPluginLoader.Core;

namespace VRoidAvatar.Game;

/// <summary>
/// SharpPluginLoader calls plugin events straight from its native hooks without catching exceptions, so an
/// exception escaping a plugin event ends the game. Every entry point of these mods goes through here.
/// </summary>
internal static class Safe
{
    public static int Errors;
    public static string? LastError;

    public static void Run(string where, Action action)
    {
        try { action(); }
        catch (Exception e) { Report(where, e); }
    }

    public static void Report(string where, Exception e)
    {
        Errors++;
        LastError = $"{where}: {e.GetType().Name}: {e.Message}";
        if (Errors <= 20) // do not flood the log if something fails every frame
        {
            try { Log.Error($"{GameLog.Tag} error in {where}: {e}"); } catch { }
        }
    }
}
