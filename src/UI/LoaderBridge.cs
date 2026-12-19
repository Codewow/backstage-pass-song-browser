using System;
using System.Reflection;

namespace BackstagePass.SongBrowser.UI;

/// <summary>
/// Optional hook into the loader: if it exposes a public static BackstagePass.Game.CustomSongs.RequestRescan(),
/// new downloads are added to the song list right away; otherwise they appear after a restart.
/// </summary>
internal static class LoaderBridge
{
    static MethodInfo _rescan;
    static bool _searched;

    public static bool RescanAvailable
    {
        get { Find(); return _rescan != null; }
    }

    static void Find()
    {
        if (_searched) return;
        _searched = true;
        try
        {
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                var t = asm.GetType("BackstagePass.Game.CustomSongs", false);
                var m = t?.GetMethod("RequestRescan", BindingFlags.Public | BindingFlags.Static, null, Type.EmptyTypes, null);
                if (m != null) { _rescan = m; break; }
            }
        }
        catch (Exception e) { Plugin.L.LogWarning("Looking for the loader's RequestRescan failed: " + e.Message); }
        Plugin.L.LogInfo(_rescan != null ? "Loader supports live rescans" : "Loader has no RequestRescan; new songs appear after a restart");
    }

    /// <summary>Asks the loader to rescan (call on the main thread). Returns false when unsupported or it failed.</summary>
    public static bool TryRescan()
    {
        Find();
        if (_rescan == null) return false;
        try { _rescan.Invoke(null, null); return true; }
        catch (Exception e) { Plugin.L.LogWarning("RequestRescan failed: " + (e.InnerException ?? e).Message); return false; }
    }
}
