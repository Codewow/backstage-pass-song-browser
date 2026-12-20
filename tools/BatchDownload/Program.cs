using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BackstagePass.SongBrowser.Core;
using BackstagePass.SongBrowser.Batch;

// Batch download from Chorus Encore with the in-game browser's client and limits.
// Usage: BatchDownload <list.txt> --out <SongsFolder>\Downloads --library <folder>[;<folder>...] [--state <file>] [--min-free-gb N] [--limit N]
// Resumable: every finished song is written to the state file; rerun the same command to continue.
// Stop it any time with Ctrl+C or by creating a file named STOP next to the state file.

var a = args.ToList();
string Opt(string name, string def = null) { int i = a.IndexOf(name); return i >= 0 && i + 1 < a.Count ? a[i + 1] : def; }
if (a.Count == 0 || a[0].StartsWith("--")) { Console.WriteLine("usage: BatchDownload <list.txt> --out <folder> --library <folders;...> [--state file] [--min-free-gb 25] [--limit N]"); return 2; }
var listFile = a[0];
var outRoot = Path.GetFullPath(Opt("--out") ?? throw new ArgumentException("--out is required"));
var libraries = (Opt("--library") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
var stateFile = Path.GetFullPath(Opt("--state") ?? Path.Combine(Path.GetDirectoryName(outRoot)!, "batch-state.tsv"));
var stopFile = Path.Combine(Path.GetDirectoryName(stateFile)!, "STOP");
long minFree = long.Parse(Opt("--min-free-gb", "25")) << 30;
int limit = int.Parse(Opt("--limit", int.MaxValue.ToString()));

var songsFolder = Path.GetDirectoryName(outRoot.TrimEnd('\\', '/'))!;
Directory.CreateDirectory(outRoot);
var temp = Path.Combine(Path.GetTempPath(), "bp-batch");
Directory.CreateDirectory(temp);
var logPath = Path.Combine(Path.GetDirectoryName(stateFile)!, "batch-log.txt");
var logW = new StreamWriter(logPath, true, new UTF8Encoding(false)) { AutoFlush = true };
void Log(string s) { var line = $"{DateTime.Now:HH:mm:ss} {s}"; Console.WriteLine(line); lock (logW) logW.WriteLine(line); }

var wanted = Matcher.Parse(File.ReadLines(listFile));
var done = new Dictionary<string, string>();
if (File.Exists(stateFile))
    foreach (var l in File.ReadLines(stateFile)) { var p = l.Split('\t'); if (p.Length >= 2) done[p[0]] = p[1]; }
var state = new StreamWriter(stateFile, true, new UTF8Encoding(false)) { AutoFlush = true };
void Record(Wanted w, string status, string detail) { state.WriteLine($"{w.Key}\t{status}\t{w.Artist} - {w.Title}\t{detail}"); done[w.Key] = status; }

Log($"{wanted.Count} unique songs in the list; {done.Count(d => d.Value != "failed")} already handled in earlier runs.");
Log("Scanning libraries for songs you already have...");
var libs = libraries.Append(outRoot).Distinct(StringComparer.OrdinalIgnoreCase).Select(r => (Root: r, Index: LibraryIndex.Scan(r))).ToList();
foreach (var l in libs) Log($"  {l.Index.SongCount} songs in {l.Root}");
var outIndex = libs.Last().Index;
bool Have(ChartInfo c) => libs.Any(l => l.Index.StatusOf(c) != LibraryStatus.NotInLibrary);

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; Log("Stopping after the current song..."); cts.Cancel(); };
using var client = new EncoreClient("BackstagePassSongBrowser/0.1.2 (batch)");
var queue = new DownloadQueue(client.DownloadSngAsync, () => outRoot, () => outIndex, temp, Log) { MaxConcurrent = 1 };

int n = 0, got = 0, owned = 0, none = 0, failed = 0; long bytes = 0;
var started = DateTime.Now;
foreach (var w in wanted)
{
    if (cts.IsCancellationRequested || File.Exists(stopFile)) { Log("Stopped (Ctrl+C or STOP file). Rerun the same command to continue."); break; }
    if (done.TryGetValue(w.Key, out var prev) && prev != "failed") continue;
    if (n++ >= limit) break;
    if (new DriveInfo(Path.GetPathRoot(outRoot)!).AvailableFreeSpace < minFree) { Log($"Stopped: less than {minFree >> 30} GB free on {Path.GetPathRoot(outRoot)}."); break; }

    var probe = new ChartInfo { Artist = w.Artist, Name = w.Title };
    if (w.Artist.Length > 0 && Have(probe)) { Record(w, "owned", "already in a library"); owned++; continue; }

    SearchResult res;
    try { res = await client.SearchAsync(new SearchQuery { Text = Matcher.SearchText(w), PerPage = 25 }, cts.Token); }
    catch (OperationCanceledException) { break; }
    catch (BrowserException e) when (e.Message.Contains("Rate limited") || e.Message.Contains("slow down"))
    { Log($"Rate limited; pausing 2 minutes. ({e.Message})"); try { await Task.Delay(TimeSpan.FromMinutes(2), cts.Token); } catch { break; } n--; continue; }
    catch (Exception e) { Log($"search failed for {w.Artist} - {w.Title}: {e.Message}"); Record(w, "failed", "search: " + e.Message); failed++; continue; }

    var pick = Matcher.Pick(w, res.Charts);
    if (pick == null && w.Artist.Length > 0)
    {
        // Second try: title only (the artist words can push the song out of the first page).
        try
        {
            var res2 = await client.SearchAsync(new SearchQuery { Text = Matcher.TitleSearchText(w), PerPage = 25 }, cts.Token);
            pick = Matcher.Pick(w, res2.Charts);
            if (pick == null) res = res2.Charts.Count > 0 && res.Charts.Count == 0 ? res2 : res;
        }
        catch (OperationCanceledException) { break; }
        catch (Exception e) { Log($"title-only search failed for {w.Artist} - {w.Title}: {e.Message}"); }
    }
    if (pick == null)
    {
        var near = string.Join(" | ", res.Charts.Take(3).Select(c => $"{c.Artist} - {c.Name}"));
        Record(w, "nomatch", w.Artist.Length == 0 ? "no artist in the list" : (near.Length > 0 ? "closest: " + near : "no results")); none++;
        continue;
    }
    if (Have(pick)) { Record(w, "owned", $"{pick.Artist} - {pick.Name} already in a library"); owned++; continue; }

    var item = queue.Enqueue(pick);
    while (!item.Finished)
    {
        if (cts.IsCancellationRequested) queue.Cancel(item);
        await Task.Delay(250);
    }
    switch (item.State)
    {
        case DownloadState.Done:
            got++; bytes += item.Total > 0 ? item.Total : 0;
            Record(w, "done", item.FinalFolder);
            Log($"[{got} new | {owned} owned | {none} no match | {failed} failed] {pick.Artist} - {pick.Name} ({pick.Charter}), {item.Total / 1048576.0:0.0} MB");
            break;
        case DownloadState.Skipped: Record(w, "owned", item.Message); owned++; break;
        case DownloadState.Canceled: Log("Canceled."); break;
        default: Record(w, "failed", item.Message); failed++; Log($"FAILED {w.Artist} - {w.Title}: {item.Message}"); break;
    }
    try { await Task.Delay(1000, cts.Token); } catch { }   // a breather between downloads, on top of the client's limits
}

var mins = (DateTime.Now - started).TotalMinutes;
Log($"Run finished: {got} downloaded ({bytes / 1073741824.0:0.00} GB), {owned} already owned, {none} without a confident match, {failed} failed, {mins:0} min.");
Log($"Full results: {stateFile}");
return 0;
