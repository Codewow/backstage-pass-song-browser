using System;
using UnityEngine;

namespace BackstagePass.SongBrowser.UI;

/// <summary>
/// Minimal IL2CPP-injected MonoBehaviour. All logic lives in the plain C# <see cref="BrowserController"/>
/// so the injected type only exposes Unity messages with no managed-only signatures.
/// </summary>
public class BrowserHost : MonoBehaviour
{
    public BrowserHost(IntPtr ptr) : base(ptr) { }

    static BrowserController _controller;

    void Awake()
    {
        _controller ??= new BrowserController();
        try { useGUILayout = false; } catch { }
    }

    /// <summary>Opens the browser (called from the Backstage menu on the main thread).</summary>
    public static void OpenFromHub() { _controller ??= new BrowserController(); _controller.OpenExternal(); }

    void Update() => _controller?.Update();

    void OnGUI() => _controller?.OnGUI();

    void OnApplicationQuit() => _controller?.Shutdown();
}
