using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BackstagePass.SongBrowser.Core;
using UnityEngine;

namespace BackstagePass.SongBrowser.UI;

/// <summary>
/// The browser overlay: IMGUI with GUI.* calls and explicit rects only (GUILayout, Toggle, sliders and scroll
/// views may be stripped from the IL2CPP build). Network and disk work runs on background tasks; results are
/// handed back through fields that OnGUI/Update read on the main thread.
/// </summary>
internal sealed class BrowserController
{
    public static volatile bool IsOpen;

    // virtual canvas (1080 units high), scaled to the screen with GUI.matrix
    float _scale = 1, W = 1920, H = 1080;
    Texture2D _white;
    GUIStyle _lbl, _lblSmall, _lblBold, _lblTitle, _lblRight;
    KeyCode _toggleKey = KeyCode.F7;
    UnityEngine.InputSystem.Key _toggleInputKey = UnityEngine.InputSystem.Key.F7;
    double _lastToggle = -10;
    readonly Stopwatch _time = Stopwatch.StartNew();
    double Now => _time.Elapsed.TotalSeconds;
    string _lastGuiError;
    UnityEngine.EventSystems.EventSystem _disabledEventSystem;
    bool _focusSearch;

    // search
    readonly EncoreClient _client = new(Plugin.UserAgent);
    string _searchText = "";
    int _instIdx, _diffIdx, _drumTypeIdx, _sortIdx;
    bool _reviewedOnly, _hideOwned;
    SearchQuery _shownQuery;            // query of the results on screen
    SearchResult _results;
    volatile SearchResult _pendingResult;
    volatile SearchQuery _pendingQuery;
    volatile string _pendingError;
    volatile bool _searching;
    int _searchSeq;
    CancellationTokenSource _searchCts;
    string _searchError;
    int _listTop;
    const int PerPage = 20;
    const float RowH = 46;

    // library
    volatile LibraryIndex _library;
    volatile bool _scanningLibrary;
    volatile int _scanCount;
    string _libraryRoot;

    // downloads
    readonly DownloadQueue _queue;
    int _queueTop;

    // status line
    string _status = "";
    double _statusTime;
    bool _statusError;

    static readonly (string Value, string Label)[] Instruments =
    {
        (null, "Any"), ("guitar", "Guitar"), ("bass", "Bass"), ("rhythm", "Rhythm"), ("keys", "Keys"), ("drums", "Drums"),
        ("guitarcoop", "Guitar co-op"), ("guitarghl", "GHL guitar"), ("bassghl", "GHL bass"),
    };
    static readonly (string Value, string Label)[] Difficulties =
        { (null, "Any"), ("expert", "Expert"), ("hard", "Hard"), ("medium", "Medium"), ("easy", "Easy") };
    static readonly (string Value, string Label)[] DrumTypes =
        { (null, "Any type"), ("fourLane", "4-lane"), ("fourLanePro", "Pro (4-lane)"), ("fiveLane", "5-lane") };
    static readonly (string Type, bool Desc, string Label)[] Sorts =
    {
        (null, false, "Best match"), ("name", false, "Title"), ("artist", false, "Artist"), ("charter", false, "Charter"),
        ("length", false, "Length"), ("year", true, "Year (newest)"), ("modifiedTime", true, "Recently updated"),
    };

    public BrowserController()
    {
        if (Enum.TryParse<KeyCode>(Plugin.ToggleKey.Value, true, out var k)) _toggleKey = k;
        else Plugin.L.LogWarning($"Unknown ToggleKey '{Plugin.ToggleKey.Value}', using F7");
        if (!Enum.TryParse(_toggleKey.ToString(), true, out _toggleInputKey)) _toggleInputKey = UnityEngine.InputSystem.Key.None;

        var temp = Path.Combine(Path.GetTempPath(), "BackstagePassSongBrowser");
        _queue = new DownloadQueue(
            (c, dest, progress, ct) => _client.DownloadSngAsync(c, dest, progress, ct),
            Plugin.DownloadsRoot, () => _library, temp, msg => Plugin.L.LogWarning(msg));
    }

    // ------------------------------------------------------------------ lifecycle

    void Toggle()
    {
        if (Now - _lastToggle < 0.3) return; // the key can arrive both via the Input System and IMGUI
        _lastToggle = Now;
        if (IsOpen) Close(); else Open();
    }

    internal void OpenExternal() { if (IsOpen) return; _lastToggle = Now; Open(); }

    void Open()
    {
        IsOpen = true;
        _focusSearch = true;
        if (Plugin.BlockGameMouse.Value)
        {
            try
            {
                var es = UnityEngine.EventSystems.EventSystem.current;
                if (es != null && es.enabled) { es.enabled = false; _disabledEventSystem = es; }
            }
            catch (Exception e) { Plugin.L.LogWarning("Could not disable EventSystem: " + e.Message); }
        }
        var root = Plugin.SongsFolder();
        if ((_library == null || root != _libraryRoot) && !_scanningLibrary) StartLibraryScan(root);
        if (_results == null && !_searching) StartSearch(BuildQuery(1));   // newest charts, like the site's front page
        Plugin.L.LogInfo("Song browser opened");
    }

    void Close()
    {
        IsOpen = false;
        try { if (_disabledEventSystem != null) _disabledEventSystem.enabled = true; } catch { }
        _disabledEventSystem = null;
        try { GUIUtility.keyboardControl = 0; } catch { }
        Plugin.L.LogInfo("Song browser closed");
    }

    public void Shutdown()
    {
        IsOpen = false;
        try { _searchCts?.Cancel(); } catch { }
        foreach (var i in _queue.Snapshot()) _queue.Cancel(i);
    }

    bool TogglePressedInputSystem()
    {
        var kb = UnityEngine.InputSystem.Keyboard.current;
        if (kb == null) return false;
        switch (_toggleKey)
        {
            case KeyCode.F1: return kb.f1Key.wasPressedThisFrame;
            case KeyCode.F2: return kb.f2Key.wasPressedThisFrame;
            case KeyCode.F3: return kb.f3Key.wasPressedThisFrame;
            case KeyCode.F4: return kb.f4Key.wasPressedThisFrame;
            case KeyCode.F5: return kb.f5Key.wasPressedThisFrame;
            case KeyCode.F6: return kb.f6Key.wasPressedThisFrame;
            case KeyCode.F7: return kb.f7Key.wasPressedThisFrame;
            case KeyCode.F8: return kb.f8Key.wasPressedThisFrame;
            case KeyCode.F9: return kb.f9Key.wasPressedThisFrame;
            case KeyCode.F10: return kb.f10Key.wasPressedThisFrame;
            case KeyCode.F11: return kb.f11Key.wasPressedThisFrame;
            case KeyCode.F12: return kb.f12Key.wasPressedThisFrame;
        }
        if (_toggleInputKey == UnityEngine.InputSystem.Key.None) return false;
        return kb[_toggleInputKey].wasPressedThisFrame;
    }

    bool _inputSystemFailed;

    public void Update()
    {
        try
        {
            // Fallback toggle through the Input System in case IMGUI key events are not delivered.
            if (!_inputSystemFailed)
            {
                try { if (TogglePressedInputSystem()) Toggle(); }
                catch (Exception e) { _inputSystemFailed = true; Plugin.L.LogWarning("Input System toggle unavailable, using IMGUI keys only: " + e.Message); }
            }

            // finished downloads: tell the loader (main thread) and the user
            while (_queue.Completed.TryDequeue(out var done))
            {
                var title = $"{TextUtil.StripTags(done.Chart.Artist)} - {TextUtil.StripTags(done.Chart.Name)}";
                if (LoaderBridge.TryRescan())
                {
                    done.Message = "added to your library";
                    SetStatus($"Downloaded {title}: added to your library.");
                }
                else
                {
                    done.Message = "installed; appears after restarting the game";
                    SetStatus($"Downloaded {title}. It will appear in the song list after you restart the game.");
                }
            }

            // search results from the background task
            var pr = _pendingResult;
            if (pr != null)
            {
                _results = pr; _shownQuery = _pendingQuery; _pendingResult = null; _listTop = 0; _searchError = null;
            }
            var pe = _pendingError;
            if (pe != null) { _searchError = pe; _pendingError = null; }
        }
        catch (Exception e) { LogOnce("Update: " + e); }
    }

    // ------------------------------------------------------------------ background work

    void StartLibraryScan(string root)
    {
        _scanningLibrary = true; _scanCount = 0; _libraryRoot = root;
        Task.Run(() =>
        {
            try { _library = LibraryIndex.Scan(root, default, n => _scanCount = n, m => Plugin.L.LogWarning(m)); }
            catch (Exception e) { Plugin.L.LogWarning("Library scan failed: " + e.Message); _library = new LibraryIndex(); }
            finally { _scanningLibrary = false; }
        });
    }

    SearchQuery BuildQuery(int page) => new()
    {
        Text = _searchText ?? "",
        Page = page,
        PerPage = PerPage,
        Instrument = Instruments[_instIdx].Value,
        Difficulty = Difficulties[_diffIdx].Value,
        DrumType = DrumTypes[_drumTypeIdx].Value,
        DrumsReviewed = _reviewedOnly,
        SortType = Sorts[_sortIdx].Type,
        SortDesc = Sorts[_sortIdx].Desc,
    };

    void StartSearch(SearchQuery q)
    {
        if (_client.TryGetCached(q, out var cached))
        {
            _results = cached; _shownQuery = q; _listTop = 0; _searchError = null;
            return;
        }
        try { _searchCts?.Cancel(); } catch { }
        var cts = _searchCts = new CancellationTokenSource();
        int seq = ++_searchSeq;
        _searching = true;
        _searchError = null;
        Task.Run(async () =>
        {
            try
            {
                var r = await _client.SearchAsync(q, cts.Token).ConfigureAwait(false);
                if (seq == Volatile.Read(ref _searchSeq)) { _pendingQuery = q; _pendingResult = r; }
            }
            catch (OperationCanceledException) { }
            catch (BrowserException e) { if (seq == Volatile.Read(ref _searchSeq)) _pendingError = e.Message; }
            catch (Exception e)
            {
                Plugin.L.LogError("search: " + e);
                if (seq == Volatile.Read(ref _searchSeq)) _pendingError = "Search failed: " + e.Message;
            }
            finally { if (seq == Volatile.Read(ref _searchSeq)) _searching = false; }
        });
    }

    int TotalPages => _results == null ? 0 : Math.Max(1, (_results.Found + PerPage - 1) / PerPage);

    // ------------------------------------------------------------------ drawing

    public void OnGUI()
    {
        try
        {
            var e = Event.current;
            if (e == null) return;
            if (e.type == EventType.KeyDown && e.keyCode == _toggleKey && _toggleKey != KeyCode.None) { Toggle(); e.Use(); return; }
            if (!IsOpen) return;

            EnsureResources();
            _scale = Math.Max(0.5f, Screen.height / 1080f * Math.Clamp(Plugin.UiScale.Value, 0.5f, 3f));
            W = Screen.width / _scale; H = Screen.height / _scale;
            GUI.matrix = Matrix4x4.Scale(new Vector3(_scale, _scale, 1));

            Fill(new Rect(0, 0, W, H), new Color(0.04f, 0.04f, 0.06f, 0.93f));
            HandleKeys(e);

            float qw = Math.Min(480, W * 0.3f);
            DrawSearch(e, new Rect(32, 20, W - qw - 80, H - 60));
            DrawQueue(e, new Rect(W - qw - 32, 20, qw, H - 60));
            DrawStatus();

            // Swallow leftover input so nothing below the overlay sees it.
            if (e.type == EventType.KeyDown || e.type == EventType.MouseDown || e.type == EventType.ScrollWheel) e.Use();
        }
        catch (Exception ex) { LogOnce("OnGUI: " + ex); }
        finally { try { GUI.matrix = Matrix4x4.identity; GUI.color = Color.white; GUI.enabled = true; } catch { } }
    }

    void HandleKeys(Event e)
    {
        if (e.type != EventType.KeyDown) return;
        switch (e.keyCode)
        {
            case KeyCode.Return:
            case KeyCode.KeypadEnter:
                StartSearch(BuildQuery(1)); e.Use(); break;
            case KeyCode.Escape:
                if (GUIUtility.keyboardControl != 0) GUIUtility.keyboardControl = 0; else Close();
                e.Use(); break;
            case KeyCode.PageDown: GoPage(+1); e.Use(); break;
            case KeyCode.PageUp: GoPage(-1); e.Use(); break;
        }
    }

    void GoPage(int delta)
    {
        if (_results == null || _shownQuery == null || _searching) return;
        int p = _shownQuery.Page + delta;
        if (p < 1 || p > TotalPages) return;
        StartSearch(_shownQuery.WithPage(p));
    }

    void DrawSearch(Event e, Rect area)
    {
        float x = area.x, w = area.width, y = area.y;
        Text(new Rect(x, y, w - 200, 34), "Song Browser  -  Chorus Encore chart search", _lblTitle);
        if (Button(new Rect(x + w - 150, y + 2, 150, 30), $"Close ({_toggleKey})")) Close();
        y += 44;

        // search row
        Text(new Rect(x, y, 70, 30), "Search", _lbl);
        GUI.SetNextControlName("bpsb_search");
        _searchText = GUI.TextField(new Rect(x + 70, y, Math.Min(560, w - 420), 30), _searchText ?? "");
        if (_focusSearch) { GUI.FocusControl("bpsb_search"); _focusSearch = false; }
        float bx = x + 70 + Math.Min(560, w - 420) + 8;
        if (Button(new Rect(bx, y, 110, 30), "Search", false, !_searching)) StartSearch(BuildQuery(1));
        string info = _searching ? "Searching..." : _results == null ? "" : $"{_results.Found} result{(_results.Found == 1 ? "" : "s")}";
        Text(new Rect(bx + 120, y, w - (bx + 120 - x), 30), info, _lblSmall, new Color(0.75f, 0.75f, 0.8f));
        y += 40;

        // filters (click to cycle)
        float fx = x;
        bool changed = false;
        if (Button(new Rect(fx, y, 190, 28), "Instrument: " + Instruments[_instIdx].Label, _instIdx != 0)) { _instIdx = (_instIdx + 1) % Instruments.Length; changed = true; }
        fx += 196;
        if (Button(new Rect(fx, y, 170, 28), "Difficulty: " + Difficulties[_diffIdx].Label, _diffIdx != 0)) { _diffIdx = (_diffIdx + 1) % Difficulties.Length; changed = true; }
        fx += 176;
        if (Instruments[_instIdx].Value == "drums")
        {
            if (Button(new Rect(fx, y, 170, 28), "Drums: " + DrumTypes[_drumTypeIdx].Label, _drumTypeIdx != 0)) { _drumTypeIdx = (_drumTypeIdx + 1) % DrumTypes.Length; changed = true; }
            fx += 176;
            if (Button(new Rect(fx, y, 170, 28), _reviewedOnly ? "Reviewed drums only" : "Reviewed: any", _reviewedOnly)) { _reviewedOnly = !_reviewedOnly; changed = true; }
            fx += 176;
        }
        if (Button(new Rect(fx, y, 200, 28), "Sort: " + Sorts[_sortIdx].Label, _sortIdx != 0)) { _sortIdx = (_sortIdx + 1) % Sorts.Length; changed = true; }
        fx += 206;
        if (Button(new Rect(fx, y, 150, 28), _hideOwned ? "Hide owned: ON" : "Hide owned: off", _hideOwned)) _hideOwned = !_hideOwned;
        fx += 156;
        string lib = _scanningLibrary ? $"Reading your library... {_scanCount}" : _library == null ? "" : $"Library: {_library.SongCount} songs";
        Text(new Rect(fx + 6, y, Math.Max(0, x + w - fx - 100), 28), lib, _lblSmall, new Color(0.65f, 0.65f, 0.7f));
        if (Button(new Rect(x + w - 90, y, 90, 28), "Rescan", false, !_scanningLibrary)) StartLibraryScan(Plugin.SongsFolder());
        if (changed && !_searching) StartSearch(BuildQuery(1));
        y += 38;

        if (_searchError != null)
        {
            Fill(new Rect(x, y, w, 28), new Color(0.6f, 0.15f, 0.1f, 0.35f));
            Text(new Rect(x + 8, y, w - 16, 28), _searchError, _lbl, new Color(1f, 0.6f, 0.5f));
            y += 34;
        }

        // results
        var rows = (_results?.Charts ?? new List<ChartInfo>())
            .Where(c => !_hideOwned || _library == null || _library.StatusOf(c) != LibraryStatus.InLibrary).ToList();
        float listH = area.yMax - y - 44;
        int fit = Math.Max(1, (int)(listH / RowH));
        var listR = new Rect(x, y, w, fit * RowH);
        Fill(listR, new Color(1, 1, 1, 0.03f));
        if (e.type == EventType.ScrollWheel && listR.Contains(e.mousePosition)) { _listTop += e.delta.y > 0 ? 2 : -2; e.Use(); }
        _listTop = Math.Clamp(_listTop, 0, Math.Max(0, rows.Count - fit));
        if (_results != null && rows.Count == 0)
            Text(new Rect(x + 12, y + 8, w - 24, 28), _results.Charts.Count == 0 ? "No charts found." : "Every chart on this page is already in your library.", _lbl, new Color(0.8f, 0.8f, 0.85f));

        for (int i = 0; i < fit && _listTop + i < rows.Count; i++)
            DrawRow(e, rows[_listTop + i], new Rect(x, y + i * RowH, w, RowH - 3));

        if (rows.Count > fit)
        {
            float frac = fit / (float)rows.Count, pos = _listTop / (float)Math.Max(1, rows.Count - fit);
            Fill(new Rect(listR.xMax - 5, listR.y + pos * listR.height * (1 - frac), 5, Math.Max(20, listR.height * frac)), new Color(1, 1, 1, 0.3f));
        }

        // paging
        float py = listR.yMax + 8;
        if (_results != null)
        {
            int page = _shownQuery?.Page ?? 1;
            if (Button(new Rect(x, py, 110, 30), "< Prev", false, !_searching && page > 1)) GoPage(-1);
            Text(new Rect(x + 120, py, 320, 30), $"Page {page} of {TotalPages}   (PgUp / PgDn)", _lbl);
            if (Button(new Rect(x + 440, py, 110, 30), "Next >", false, !_searching && page < TotalPages)) GoPage(+1);
        }
        Text(new Rect(x + 570, py, w - 570, 30), "Enter: search   Esc: close   Downloads go to " + Plugin.DownloadsRoot(), _lblSmall, new Color(0.6f, 0.6f, 0.65f));
    }

    void DrawRow(Event e, ChartInfo c, Rect r)
    {
        if (r.Contains(e.mousePosition)) Fill(r, new Color(1, 1, 1, 0.06f));
        else Fill(r, new Color(1, 1, 1, 0.02f));
        float bw = 130, tagW = 150;
        float tx = r.x + 8, tw = r.width - bw - tagW - 24;

        string title = TextUtil.StripTags(c.Name) ?? "?";
        string artist = TextUtil.StripTags(c.Artist) ?? "";
        string album = string.IsNullOrWhiteSpace(c.Album) ? "" : "   -   " + TextUtil.StripTags(c.Album);
        Text(new Rect(tx, r.y + 1, tw * 0.5f, 22), title, _lblBold);
        Text(new Rect(tx + tw * 0.5f, r.y + 1, tw * 0.5f, 22), artist + album, _lbl, new Color(0.85f, 0.85f, 0.9f));
        string line2 = $"{c.LengthText}   by {TextUtil.StripTags(c.Charter) ?? "?"}   {c.PartsText()}";
        Text(new Rect(tx, r.y + 22, tw, 20), line2, _lblSmall, new Color(0.65f, 0.85f, 1f));

        var status = _library?.StatusOf(c) ?? LibraryStatus.NotInLibrary;
        var tagR = new Rect(r.xMax - bw - tagW - 8, r.y, tagW, r.height);
        if (status == LibraryStatus.InLibrary) Text(tagR, "In your library", _lblRight, new Color(0.5f, 1f, 0.6f));
        else if (status == LibraryStatus.Similar) Text(tagR, "Other chart owned", _lblRight, new Color(1f, 0.85f, 0.45f));

        var item = _queue.Find(c.Md5);
        var btn = new Rect(r.xMax - bw - 4, r.y + 7, bw, r.height - 14);
        if (item == null || item.State is DownloadState.Failed or DownloadState.Canceled)
        {
            string label = item == null ? (status == LibraryStatus.InLibrary ? "Download again" : "Download") : "Retry";
            if (Button(btn, label)) Enqueue(c);
        }
        else
        {
            string label = item.State switch
            {
                DownloadState.Queued => "Queued",
                DownloadState.Downloading => $"{item.Progress * 100:0}%",
                DownloadState.Extracting => "Unpacking",
                DownloadState.Done => "Downloaded",
                DownloadState.Skipped => "Already have",
                _ => item.State.ToString(),
            };
            Button(btn, label, item.State == DownloadState.Done, false);
            if (item.State is DownloadState.Downloading or DownloadState.Extracting)
                Fill(new Rect(btn.x, btn.yMax - 3, btn.width * item.Progress, 3), new Color(0.3f, 0.8f, 1f));
        }
    }

    void Enqueue(ChartInfo c)
    {
        _queue.MaxConcurrent = Math.Clamp(Plugin.MaxConcurrentDownloads.Value, 1, 2);
        if (string.IsNullOrEmpty(c.Md5)) { SetStatus("This result can't be downloaded (no chart hash).", true); return; }
        _queue.Enqueue(c);
    }

    void DrawQueue(Event e, Rect area)
    {
        Fill(area, new Color(1, 1, 1, 0.04f));
        float x = area.x + 10, w = area.width - 20, y = area.y + 8;
        var items = _queue.Snapshot();
        Text(new Rect(x, y, w - 130, 30), $"Downloads ({items.Count(i => !i.Finished)} active)", _lblBold);
        if (Button(new Rect(x + w - 120, y + 2, 120, 26), "Clear finished", false, items.Any(i => i.Finished))) _queue.ClearFinished();
        y += 38;
        if (items.Count == 0)
        {
            Text(new Rect(x, y, w, 60), "Nothing queued. Press Download on a result.\nCharts are unpacked into a new folder; nothing in your songs folder is replaced.", _lblSmall, new Color(0.7f, 0.7f, 0.75f));
            return;
        }
        const float ih = 74;
        int fit = Math.Max(1, (int)((area.yMax - y - 8) / ih));
        var listR = new Rect(area.x, y, area.width, fit * ih);
        if (e.type == EventType.ScrollWheel && listR.Contains(e.mousePosition)) { _queueTop += e.delta.y > 0 ? 1 : -1; e.Use(); }
        _queueTop = Math.Clamp(_queueTop, 0, Math.Max(0, items.Count - fit));

        for (int i = 0; i < fit && _queueTop + i < items.Count; i++)
        {
            var it = items[_queueTop + i];
            var r = new Rect(x, y + i * ih, w, ih - 6);
            Fill(r, new Color(1, 1, 1, 0.04f));
            Text(new Rect(r.x + 6, r.y + 2, r.width - 100, 22), TextUtil.StripTags(it.Chart.Name) ?? "?", _lbl);
            Text(new Rect(r.x + 6, r.y + 22, r.width - 100, 18), TextUtil.StripTags(it.Chart.Artist) ?? "", _lblSmall, new Color(0.75f, 0.75f, 0.8f));

            var bar = new Rect(r.x + 6, r.y + 44, r.width - 110, 8);
            Fill(bar, new Color(1, 1, 1, 0.1f));
            var col = it.State switch
            {
                DownloadState.Failed => new Color(1f, 0.4f, 0.3f),
                DownloadState.Done => new Color(0.4f, 0.9f, 0.5f),
                DownloadState.Skipped or DownloadState.Canceled => new Color(0.6f, 0.6f, 0.6f),
                _ => new Color(0.3f, 0.8f, 1f),
            };
            Fill(new Rect(bar.x, bar.y, bar.width * (it.State is DownloadState.Skipped or DownloadState.Canceled or DownloadState.Failed ? 1 : it.Progress), bar.height), col);

            string state = it.State switch
            {
                DownloadState.Queued => "waiting",
                DownloadState.Downloading => it.Total > 0 ? $"downloading {it.Bytes / 1048576.0:0.0} / {it.Total / 1048576.0:0.0} MB" : $"downloading {it.Bytes / 1048576.0:0.0} MB",
                DownloadState.Extracting => "unpacking",
                DownloadState.Done => it.Message ?? "done",
                _ => it.Message ?? it.State.ToString().ToLowerInvariant(),
            };
            Text(new Rect(r.x + 6, r.y + 52, r.width - 12, 18), state, _lblSmall, it.State == DownloadState.Failed ? new Color(1f, 0.6f, 0.5f) : new Color(0.75f, 0.85f, 0.75f));

            var b = new Rect(r.xMax - 92, r.y + 8, 88, 28);
            if (!it.Finished) { if (Button(b, "Cancel")) _queue.Cancel(it); }
            else if (it.State is DownloadState.Failed or DownloadState.Canceled) { if (Button(b, "Retry")) { _queue.MaxConcurrent = Math.Clamp(Plugin.MaxConcurrentDownloads.Value, 1, 2); _queue.Retry(it); } }
        }
    }

    // ------------------------------------------------------------------ helpers

    void LogOnce(string msg)
    {
        if (msg == _lastGuiError) return;
        _lastGuiError = msg;
        Plugin.L.LogError(msg);
        SetStatus("internal error, see BepInEx log", true);
    }

    void EnsureResources()
    {
        if (_white == null)
        {
            _white = new Texture2D(1, 1);
            _white.SetPixel(0, 0, Color.white);
            _white.Apply();
            _white.hideFlags = HideFlags.HideAndDontSave;
        }
        if (_lbl == null)
        {
            _lbl = MakeStyle(14, TextAnchor.MiddleLeft, false);
            _lblSmall = MakeStyle(12, TextAnchor.MiddleLeft, false);
            _lblRight = MakeStyle(13, TextAnchor.MiddleRight, true);
            _lblBold = MakeStyle(15, TextAnchor.MiddleLeft, true);
            _lblTitle = MakeStyle(22, TextAnchor.MiddleLeft, true);
        }
    }

    static GUIStyle MakeStyle(int size, TextAnchor anchor, bool bold)
    {
        var s = new GUIStyle(GUI.skin.label);
        s.fontSize = size;
        s.alignment = anchor;
        s.wordWrap = false;
        s.clipping = TextClipping.Clip;
        if (bold) s.fontStyle = FontStyle.Bold;
        s.normal.textColor = Color.white;
        return s;
    }

    void Fill(Rect r, Color c)
    {
        GUI.color = c;
        GUI.DrawTexture(r, _white);
        GUI.color = Color.white;
    }

    void Text(Rect r, string s, GUIStyle st = null, Color? c = null)
    {
        if (c.HasValue) GUI.color = c.Value;
        GUI.Label(r, s ?? "", st ?? _lbl);
        GUI.color = Color.white;
    }

    bool Button(Rect r, string label, bool active = false, bool enabled = true)
    {
        var prevEnabled = GUI.enabled;
        if (!enabled) GUI.enabled = false;
        GUI.backgroundColor = active ? new Color(0.3f, 0.8f, 1f) : Color.white;
        bool clicked = GUI.Button(r, label);
        GUI.backgroundColor = Color.white;
        GUI.enabled = prevEnabled;
        return clicked && enabled;
    }

    void SetStatus(string s, bool error = false)
    {
        _status = s; _statusTime = Now; _statusError = error;
        if (error) Plugin.L.LogWarning(s); else Plugin.L.LogInfo(s);
    }

    void DrawStatus()
    {
        if (string.IsNullOrEmpty(_status)) return;
        if (Now - _statusTime > 20 && !_statusError) return;
        var r = new Rect(8, H - 32, W - 16, 26);
        Fill(r, new Color(0, 0, 0, 0.7f));
        Text(new Rect(r.x + 8, r.y, r.width - 16, r.height), _status, _lbl, _statusError ? new Color(1f, 0.5f, 0.4f) : new Color(0.7f, 1f, 0.7f));
    }
}
