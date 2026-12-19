using System;
using System.IO;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using HarmonyLib;
using Il2CppInterop.Runtime.Injection;
using BackstagePass.SongBrowser.UI;
using UnityEngine;

namespace BackstagePass.SongBrowser;

[BepInDependency("local.backstagepass.modmanager", BepInDependency.DependencyFlags.SoftDependency)]
[BepInPlugin(Guid, "Backstage Pass Song Browser", Version)]
[BepInDependency(LoaderGuid, BepInDependency.DependencyFlags.SoftDependency)]
public class Plugin : BasePlugin
{
    public const string Guid = "local.backstagepass.songbrowser";
    public const string Version = "0.1.2";
    public const string LoaderGuid = "local.backstagepass";
    public const string UserAgent = "BackstagePassSongBrowser/" + Version;
    internal static ManualLogSource L;

    internal static ConfigEntry<string> ToggleKey;
    internal static ConfigEntry<string> SongsFolderOverride;
    internal static ConfigEntry<string> DownloadFolderName;
    internal static ConfigEntry<int> MaxConcurrentDownloads;
    internal static ConfigEntry<float> UiScale;
    internal static ConfigEntry<bool> BlockGameInput;
    internal static ConfigEntry<bool> BlockGameMouse;

    public override void Load()
    {
        L = Log;
        ToggleKey = Config.Bind("General", "ToggleKey", "F7", "Key that opens/closes the song browser (UnityEngine.KeyCode name, e.g. F7).");
        SongsFolderOverride = Config.Bind("General", "SongsFolder", "",
            "Songs folder to download into. Empty = use the Backstage Pass loader's SongsFolder setting.");
        UiScale = Config.Bind("General", "UiScale", 1.0f, "Extra UI scale on top of automatic scaling to the screen height (1080p = 1.0).");
        BlockGameInput = Config.Bind("General", "BlockGameInput", true, "Stop the game's menus from reacting to keyboard/controller input while the browser is open.");
        BlockGameMouse = Config.Bind("General", "BlockGameMouse", true, "Disable the game's UI EventSystem (mouse clicks) while the browser is open.");
        DownloadFolderName = Config.Bind("Downloads", "DownloadFolderName", "Downloads",
            "Charts are installed into <SongsFolder>\\<DownloadFolderName>\\<Artist - Title (Charter)>.");
        MaxConcurrentDownloads = Config.Bind("Downloads", "MaxConcurrentDownloads", 1,
            new ConfigDescription("How many charts download at the same time.", new AcceptableValueRange<int>(1, 2)));

        ClassInjector.RegisterTypeInIl2Cpp<BrowserHost>();
        var go = new GameObject("BackstagePassSongBrowser");
        UnityEngine.Object.DontDestroyOnLoad(go);
        go.hideFlags = HideFlags.HideAndDontSave;
        go.AddComponent<BrowserHost>();

        try { InputBlock.Apply(new Harmony(Guid)); }
        catch (Exception e) { L.LogWarning("Input blocking hooks failed: " + e.Message); }
        L.LogInfo($"Song browser ready. Press {ToggleKey.Value} in the menus. Songs folder: {SongsFolder()}");
            HubRegistration.TryRegister(Log);
    }

    /// <summary>The configured songs folder: this plugin's override, else the loader's [General] SongsFolder.</summary>
    internal static string SongsFolder()
    {
        var o = SongsFolderOverride?.Value?.Trim();
        if (!string.IsNullOrEmpty(o)) return o;
        try
        {
            var cfg = Path.Combine(Paths.ConfigPath, LoaderGuid + ".cfg");
            if (File.Exists(cfg))
            {
                bool general = false;
                foreach (var line in File.ReadLines(cfg))
                {
                    var l = line.Trim();
                    if (l.StartsWith("[")) { general = l.Equals("[General]", StringComparison.OrdinalIgnoreCase); continue; }
                    if (general && l.StartsWith("SongsFolder", StringComparison.Ordinal) && l.Contains('='))
                    {
                        var key = l.Substring(0, l.IndexOf('=')).Trim();
                        var v = l.Substring(l.IndexOf('=') + 1).Trim();
                        if (key == "SongsFolder" && v.Length > 0) return v;
                    }
                }
            }
        }
        catch { }
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Clone Hero", "Songs");
    }

    internal static string DownloadsRoot()
    {
        var name = Core.FolderNames.Sanitize(DownloadFolderName?.Value ?? "Downloads", 60);
        return Path.Combine(SongsFolder(), name);
    }
}
