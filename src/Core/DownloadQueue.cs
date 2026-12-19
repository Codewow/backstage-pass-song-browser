using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace BackstagePass.SongBrowser.Core;

public enum DownloadState { Queued, Downloading, Extracting, Done, Skipped, Failed, Canceled }

public sealed class DownloadItem
{
    public ChartInfo Chart;
    public volatile DownloadState State;
    public long Bytes, Total;            // written by the worker, read by the UI (torn reads only affect the progress bar)
    public volatile float ExtractProgress;
    public volatile string Message;      // error / skip reason / result folder
    public string FinalFolder;
    internal CancellationTokenSource Cts = new();

    public bool Finished => State is DownloadState.Done or DownloadState.Skipped or DownloadState.Failed or DownloadState.Canceled;
    public float Progress => State switch
    {
        DownloadState.Downloading => Total > 0 ? (float)Math.Clamp(Bytes / (double)Total, 0, 1) : 0,
        DownloadState.Extracting => ExtractProgress,
        DownloadState.Done => 1,
        _ => 0,
    };
}

/// <summary>Downloads charts one (or a few) at a time on background tasks and installs each as a new folder under
/// the downloads folder. Never deletes or overwrites anything in the songs folder: each chart goes to a fresh
/// folder ("name (2)" if taken), assembled in a temp folder first; only the plugin's own temp files are deleted.</summary>
public sealed class DownloadQueue
{
    /// <summary>Downloads the .sng for a chart into a new file: (chart, destFile, progress(bytes, total), ct).</summary>
    public delegate Task Fetcher(ChartInfo chart, string destFile, Action<long, long> progress, CancellationToken ct);

    readonly Fetcher _fetch;
    readonly Func<string> _downloadsRoot;      // evaluated per job so config changes apply
    readonly Func<LibraryIndex> _library;
    readonly string _tempRoot;
    readonly Action<string> _log;
    readonly object _lock = new();
    readonly List<DownloadItem> _items = new();
    int _running;
    public int MaxConcurrent = 1;

    /// <summary>Items that finished successfully, for the main thread to pick up (rescan, notices).</summary>
    public readonly ConcurrentQueue<DownloadItem> Completed = new();

    public DownloadQueue(Fetcher fetch, Func<string> downloadsRoot, Func<LibraryIndex> library, string tempRoot, Action<string> log = null)
    {
        _fetch = fetch; _downloadsRoot = downloadsRoot; _library = library; _tempRoot = tempRoot; _log = log;
    }

    public List<DownloadItem> Snapshot() { lock (_lock) return _items.ToList(); }

    public DownloadItem Find(string md5)
    {
        lock (_lock) return _items.LastOrDefault(i => string.Equals(i.Chart.Md5, md5, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Queues a chart unless it is already queued/running/done in this session.</summary>
    public DownloadItem Enqueue(ChartInfo c)
    {
        lock (_lock)
        {
            var existing = _items.LastOrDefault(i => string.Equals(i.Chart.Md5, c.Md5, StringComparison.OrdinalIgnoreCase));
            if (existing != null && existing.State is not (DownloadState.Failed or DownloadState.Canceled)) return existing;
            var item = new DownloadItem { Chart = c, State = DownloadState.Queued };
            _items.Add(item);
            Pump();
            return item;
        }
    }

    public void Cancel(DownloadItem item)
    {
        lock (_lock)
        {
            if (item.Finished) return;
            if (item.State == DownloadState.Queued) { item.State = DownloadState.Canceled; item.Message = "canceled"; }
            item.Cts.Cancel();
        }
    }

    public void Retry(DownloadItem item)
    {
        lock (_lock)
        {
            if (item.State is not (DownloadState.Failed or DownloadState.Canceled)) return;
            _items.Remove(item);
        }
        Enqueue(item.Chart);
    }

    public void ClearFinished() { lock (_lock) _items.RemoveAll(i => i.Finished); }

    public bool Busy { get { lock (_lock) return _items.Any(i => !i.Finished); } }

    void Pump()   // under _lock
    {
        int max = Math.Clamp(MaxConcurrent, 1, 2);
        while (_running < max)
        {
            var next = _items.FirstOrDefault(i => i.State == DownloadState.Queued);
            if (next == null) return;
            next.State = DownloadState.Downloading;
            _running++;
            Task.Run(() => RunAsync(next));
        }
    }

    async Task RunAsync(DownloadItem item)
    {
        try { await Process(item).ConfigureAwait(false); }
        catch (OperationCanceledException) { item.State = DownloadState.Canceled; item.Message = "canceled"; }
        catch (BrowserException e) { item.State = DownloadState.Failed; item.Message = e.Message; _log?.Invoke($"download {item.Chart.Md5}: {e.Message}"); }
        catch (Exception e) { item.State = DownloadState.Failed; item.Message = e.GetType().Name + ": " + e.Message; _log?.Invoke($"download {item.Chart.Md5}: {e}"); }
        finally
        {
            lock (_lock) { _running--; Pump(); }
        }
    }

    async Task Process(DownloadItem item)
    {
        var c = item.Chart;
        var ct = item.Cts.Token;
        var root = _downloadsRoot();
        var songsFolder = Path.GetDirectoryName(Path.GetFullPath(root).TrimEnd('\\', '/'));
        if (songsFolder == null || !Directory.Exists(songsFolder))
            throw new BrowserException($"Songs folder not found: {songsFolder}. Set SongsFolder in the loader's config.");
        if (_library()?.HasMd5(c.Md5) == true)
        {
            item.State = DownloadState.Skipped;
            item.Message = "already downloaded (this exact chart is in your library)";
            return;
        }

        var work = Path.Combine(_tempRoot, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            var sng = Path.Combine(work, "chart.sng");
            await _fetch(c, sng, (b, t) => { item.Bytes = b; item.Total = t; }, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();

            item.State = DownloadState.Extracting;
            var staged = Path.Combine(work, "song");
            ExtractResult res;
            try { res = SngExtractor.Extract(sng, staged, ct, p => item.ExtractProgress = (float)p); }
            catch (InvalidDataException e) { throw new BrowserException("The downloaded file is not a valid chart: " + e.Message, e); }
            foreach (var w in res.Warnings) _log?.Invoke($"{c.FolderTitle}: {w}");
            if (!res.HasNotes) throw new BrowserException("The chart has no notes.mid or notes.chart, so the game couldn't play it.");
            File.WriteAllText(Path.Combine(staged, LibraryIndex.SidecarName), LibraryIndex.SidecarJson(c, EncoreClient.DownloadUrl(c)), new UTF8Encoding(false));
            ct.ThrowIfCancellationRequested();

            Directory.CreateDirectory(root);
            var final = Install(staged, root, FolderNames.Sanitize(c.FolderTitle));
            item.FinalFolder = final;
            item.Message = final;
            item.State = DownloadState.Done;
            _library()?.Add(res.Artist ?? c.Artist, res.Name ?? c.Name, res.Charter ?? c.Charter, c.Md5);
            Completed.Enqueue(item);
        }
        finally
        {
            try { Directory.Delete(work, true); } catch (Exception e) { _log?.Invoke($"could not clean temp folder {work}: {e.Message}"); }
        }
    }

    /// <summary>Moves the staged folder to a new, unused folder under <paramref name="root"/>. Falls back to a copy
    /// (song.ini last) when the temp folder is on another drive.</summary>
    public static string Install(string staged, string root, string name)
    {
        for (int attempt = 0; ; attempt++)
        {
            var final = FolderNames.Unique(root, name);
            try
            {
                if (SameVolume(staged, root)) { Directory.Move(staged, final); return final; }
                Directory.CreateDirectory(root);
                // Claim the folder: CreateDirectory succeeds on an existing folder, so check it is still new and empty.
                var di = Directory.CreateDirectory(final);
                if (di.EnumerateFileSystemInfos().Any()) { if (attempt < 3) continue; throw new IOException("destination folder is not empty"); }
                CopyTree(staged, final);
                return final;
            }
            catch (IOException) when (attempt < 3 && Directory.Exists(final) && SameVolume(staged, root)) { /* taken meanwhile; pick another name */ }
        }
    }

    static bool SameVolume(string a, string b) =>
        string.Equals(Path.GetPathRoot(Path.GetFullPath(a)), Path.GetPathRoot(Path.GetFullPath(b)), StringComparison.OrdinalIgnoreCase);

    static void CopyTree(string src, string dst)
    {
        var files = Directory.GetFiles(src, "*", SearchOption.AllDirectories)
            .OrderBy(f => Path.GetFileName(f).Equals("song.ini", StringComparison.OrdinalIgnoreCase) ? 1 : 0).ToList();
        foreach (var f in files)
        {
            var rel = Path.GetRelativePath(src, f);
            var to = Path.Combine(dst, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(to));
            File.Copy(f, to, overwrite: false);
        }
    }
}
