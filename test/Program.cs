using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BackstagePass.SongBrowser.Core;

// Offline tests for the song browser core (no game, no network).
// Optional argument: path to a real .sng downloaded from the chart site (default: %TEMP%\bpsb-scratch\dl\*.sng).

int pass = 0, fail = 0;
void Check(bool ok, string what)
{
    if (ok) pass++; else { fail++; Console.WriteLine("FAIL: " + what); }
}
void Throws<T>(Action a, string what) where T : Exception
{
    try { a(); fail++; Console.WriteLine("FAIL (no exception): " + what); }
    catch (T) { pass++; }
    catch (Exception e) { fail++; Console.WriteLine($"FAIL (wrong exception {e.GetType().Name}: {e.Message}): {what}"); }
}

var scratch = Path.Combine(Path.GetTempPath(), "bpsb-test-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(scratch);
string NewDir(string name) { var d = Path.Combine(scratch, name); Directory.CreateDirectory(d); return d; }
var rng = new Random(1234);
byte[] Bytes(int n) { var b = new byte[n]; rng.NextBytes(b); return b; }

string BuildSng(string path, IEnumerable<KeyValuePair<string, string>> meta, IList<(string, byte[])> files, byte[] mask = null)
{
    mask ??= Bytes(16);
    using var fs = File.Create(path);
    SngPackage.Write(fs, meta, files, mask);
    return path;
}

try
{
    // ---------------------------------------------------------------- masking matches the spec pseudo code
    {
        var mask = Enumerable.Range(0, 16).Select(i => (byte)(i * 17 + 3)).ToArray();
        var data = Bytes(1000);
        var buf = (byte[])data.Clone();
        SngPackage.Mask(mask, buf, buf.Length, 0);
        bool spec = true;
        for (int i = 0; i < data.Length; i++)
        {
            byte key = (byte)(mask[i % 16] ^ (i & 0xFF));
            if (buf[i] != (byte)(data[i] ^ key)) { spec = false; break; }
        }
        Check(spec, "mask = xorMask[i % 16] ^ (i & 0xFF)");
        // chunked unmasking at an offset equals whole-buffer unmasking
        var part = buf.Skip(300).Take(500).ToArray();
        SngPackage.Mask(mask, part, part.Length, 300);
        Check(part.SequenceEqual(data.Skip(300).Take(500)), "mask with file offset");
    }

    // ---------------------------------------------------------------- round trip
    var meta = new List<KeyValuePair<string, string>>
    {
        new("name", "Test Song"), new("artist", "Tëst Ärtist"), new("charter", "<color=#FF0000>Someone</color>"),
        new("diff_guitar", "4"), new("loading_phrase", "a = b"), new("song_length", "123456"),
    };
    var files = new List<(string, byte[])>
    {
        ("notes.chart", Encoding.UTF8.GetBytes("[Song]\r\n{\r\n  Resolution = 192\r\n}\r\n")),
        ("song.opus", Bytes(200_000)),        // bigger than the 80 KB copy buffer
        ("album.jpg", Bytes(257)),
        ("empty.txt", Array.Empty<byte>()),
        ("extra/inner.png", Bytes(1000)),
    };
    var sngPath = BuildSng(Path.Combine(scratch, "rt.sng"), meta, files);
    using (var fs = File.OpenRead(sngPath))
    {
        var pkg = SngPackage.Read(fs);
        Check(pkg.Version == 1, "version 1");
        Check(pkg.Metadata.Count == meta.Count && pkg.Metadata.Zip(meta).All(p => p.First.Key == p.Second.Key && p.First.Value == p.Second.Value), "metadata round trip");
        Check(pkg.Files.Count == files.Count, "file count");
        for (int i = 0; i < files.Count; i++)
        {
            Check(pkg.Files[i].Name == files[i].Item1, "file name " + i);
            Check(pkg.ReadFile(fs, pkg.Files[i]).SequenceEqual(files[i].Item2), "file data " + files[i].Item1);
        }
    }
    {
        var dest = Path.Combine(scratch, "rt-out");
        double lastProgress = -1;
        var res = SngExtractor.Extract(sngPath, dest, default, p => lastProgress = p);
        Check(res.HasNotes, "notes detected");
        Check(res.Warnings.Count == 0, "no warnings: " + string.Join("; ", res.Warnings));
        Check(Math.Abs(lastProgress - 1) < 1e-9, "progress reaches 1");
        foreach (var (n, d) in files)
            Check(File.ReadAllBytes(Path.Combine(dest, n.Replace('/', Path.DirectorySeparatorChar))).SequenceEqual(d), "extracted " + n);
        var ini = LibraryIndex.ReadIni(Path.Combine(dest, "song.ini"));
        Check(ini.Count == meta.Count && meta.All(kv => ini.TryGetValue(kv.Key, out var v) && v == kv.Value), "song.ini holds every metadata pair");
        Check(File.ReadAllText(Path.Combine(dest, "song.ini")).StartsWith("[song]\r\n"), "song.ini starts with [song]");
        Check(res.Name == "Test Song" && res.Artist == "Tëst Ärtist", "result metadata");
        Throws<IOException>(() => SngExtractor.Extract(sngPath, dest), "extracting into a non-empty folder is refused");
    }

    // ---------------------------------------------------------------- song.ini cleaning
    {
        var ini = SngExtractor.BuildSongIni(new[] { new KeyValuePair<string, string>("na=me;", "line1\r\nline2"), new KeyValuePair<string, string>("", "x") });
        Check(ini == "[song]\r\nname = line1line2\r\n", "ini keys/values cleaned: " + ini.Replace("\r\n", "|"));
    }

    // ---------------------------------------------------------------- unsafe names and contained song.ini
    {
        var p = BuildSng(Path.Combine(scratch, "unsafe.sng"), meta, new List<(string, byte[])>
        {
            ("notes.mid", Bytes(10)), ("../evil.txt", Bytes(5)), ("a\\b.txt", Bytes(5)), ("CON.txt", Bytes(5)),
            ("x/../y.txt", Bytes(5)), ("song.ini", Encoding.UTF8.GetBytes("[song]\nname = wrong\n")), ("trail. ", Bytes(3)),
            ("notes.mid", Bytes(10)),
        });
        var dest = Path.Combine(scratch, "unsafe-out");
        var res = SngExtractor.Extract(p, dest);
        Check(!File.Exists(Path.Combine(scratch, "evil.txt")), "no path traversal");
        Check(Directory.GetFiles(dest, "*", SearchOption.AllDirectories).Select(Path.GetFileName).OrderBy(x => x).SequenceEqual(new[] { "notes.mid", "song.ini" }), "only safe files written");
        Check(res.Warnings.Count == 6, "6 warnings (4 unsafe, 1 trailing, 1 duplicate): " + res.Warnings.Count);
        Check(LibraryIndex.ReadIni(Path.Combine(dest, "song.ini"))["name"] == "Test Song", "metadata wins over a contained song.ini");

        var p2 = BuildSng(Path.Combine(scratch, "nometa.sng"), Array.Empty<KeyValuePair<string, string>>(), new List<(string, byte[])>
            { ("notes.chart", Bytes(10)), ("song.ini", Encoding.UTF8.GetBytes("[song]\nname = kept\n")) });
        SngExtractor.Extract(p2, Path.Combine(scratch, "nometa-out"));
        Check(LibraryIndex.ReadIni(Path.Combine(scratch, "nometa-out", "song.ini"))["name"] == "kept", "contained song.ini kept without metadata");
    }

    // ---------------------------------------------------------------- malformed files
    {
        var good = File.ReadAllBytes(sngPath);
        void Bad(byte[] bytes, string what)
        {
            var p = Path.Combine(scratch, "bad-" + Guid.NewGuid().ToString("N") + ".sng");
            File.WriteAllBytes(p, bytes);
            Throws<InvalidDataException>(() => { using var f = File.OpenRead(p); SngPackage.Read(f); }, what);
        }
        var b1 = (byte[])good.Clone(); b1[0] = (byte)'X'; Bad(b1, "bad magic");
        var b2 = (byte[])good.Clone(); b2[6] = 2; Bad(b2, "unknown version");
        Bad(good.Take(good.Length - 10).ToArray(), "truncated download");
        Bad(good.Take(20).ToArray(), "tiny file");
        long metaLen = BitConverter.ToInt64(good, SngPackage.HeaderSize);
        long idx = SngPackage.HeaderSize + 8 + metaLen + 8 + 8;   // first FileMeta
        int nameLen = good[idx];
        var b3 = (byte[])good.Clone();
        BitConverter.GetBytes((ulong)good.Length).CopyTo(b3, idx + 1 + nameLen + 8);
        Bad(b3, "file offset outside data");
        var b4 = (byte[])good.Clone();
        BitConverter.GetBytes(ulong.MaxValue - 5).CopyTo(b4, SngPackage.HeaderSize);
        Bad(b4, "huge metadata length");
    }

    // ---------------------------------------------------------------- chart md5 (scan-chart algorithm)
    {
        var md5 = SngExtractor.ChartMd5(new[] { ("b.txt", new byte[] { 2 }), ("a.txt", new byte[] { 1 }) });
        var expect = Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes("a.txt").Concat(new byte[] { 1 }).Concat(Encoding.UTF8.GetBytes("b.txt")).Concat(new byte[] { 2 }).ToArray())).ToLowerInvariant();
        Check(md5 == expect, "chart md5 sorts by name and hashes name + data");
    }

    // ---------------------------------------------------------------- folder names
    {
        Check(FolderNames.Sanitize("AC/DC - Back: In <b>Black</b>? (Me*)") == "AC_DC - Back - In Black_ (Me_)", "sanitize: " + FolderNames.Sanitize("AC/DC - Back: In <b>Black</b>? (Me*)"));
        Check(FolderNames.Sanitize("CON") == "_CON", "reserved name");
        Check(FolderNames.Sanitize("...") == "Chart", "dots only");
        Check(FolderNames.Sanitize("name. . ") == "name", "trailing dots/spaces");
        Check(FolderNames.Sanitize("..\\..\\x") == "_.._x", "no traversal: " + FolderNames.Sanitize("..\\..\\x"));
        Check(FolderNames.Sanitize(new string('a', 300)).Length == 100, "length cap");
        var parent = NewDir("unique");
        Directory.CreateDirectory(Path.Combine(parent, "Song"));
        Directory.CreateDirectory(Path.Combine(parent, "Song (2)"));
        Check(Path.GetFileName(FolderNames.Unique(parent, "Song")) == "Song (3)", "unique suffix");
        Check(Path.GetFileName(FolderNames.Unique(parent, "Other")) == "Other", "unique free name");
        var c = new ChartInfo { Artist = "Art", Name = "Ti<i>tle</i>", Charter = null };
        Check(c.FolderTitle == "Art - Title (Unknown Charter)", "folder title: " + c.FolderTitle);
    }

    // ---------------------------------------------------------------- library index
    {
        var songs = NewDir("songs");
        void Song(string rel, string ini, string sidecarMd5 = null)
        {
            var d = Path.Combine(songs, rel); Directory.CreateDirectory(d);
            File.WriteAllText(Path.Combine(d, "song.ini"), ini);
            if (sidecarMd5 != null) File.WriteAllText(Path.Combine(d, LibraryIndex.SidecarName), "{\"md5\":\"" + sidecarMd5 + "\"}");
        }
        Song("a", "[Song]\nname = Through the Fire and Flames\nartist = DragonForce\ncharter = <b>Someone</b>\n");
        Song("b/c", "[song]\r\nName=Hello\r\nArtist=World\r\nfrets=Old Charter\r\n");
        Song("d", "[song]\nname = Whatever\nartist = X\ncharter = Y\n", "0123456789abcdef0123456789abcdef");
        Song("e", "[other]\nname = Not A Song Section\n");
        var idx = LibraryIndex.Scan(songs);
        Check(idx.SongCount == 4, "4 song.ini files scanned: " + idx.SongCount);
        Check(idx.StatusOf(new ChartInfo { Name = "Through The Fire & Flames", Artist = "Dragonforce", Charter = "someone" }) == LibraryStatus.InLibrary, "normalized exact match");
        Check(idx.StatusOf(new ChartInfo { Name = "Through the Fire and Flames", Artist = "DragonForce", Charter = "Other" }) == LibraryStatus.Similar, "other charter = similar");
        Check(idx.StatusOf(new ChartInfo { Name = "Hello", Artist = "World", Charter = "Old Charter" }) == LibraryStatus.InLibrary, "frets used as charter");
        Check(idx.StatusOf(new ChartInfo { Name = "Different", Artist = "Z", Charter = "Q", Md5 = "0123456789ABCDEF0123456789ABCDEF" }) == LibraryStatus.InLibrary, "sidecar md5 match");
        Check(idx.StatusOf(new ChartInfo { Name = "Nope", Artist = "Nobody" }) == LibraryStatus.NotInLibrary, "no match");
        Check(LibraryIndex.Scan(Path.Combine(scratch, "missing")).SongCount == 0, "missing folder scans empty");
    }

    // ---------------------------------------------------------------- API request/response shapes
    {
        var q = new SearchQuery { Text = "  through the fire ", Page = 2, Instrument = "drums", Difficulty = "expert", DrumType = "fourLanePro", SortType = "length", SortDesc = true };
        var json = q.ToJson();
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var r = doc.RootElement;
        Check(r.GetProperty("search").GetString() == "through the fire", "search text trimmed");
        Check(r.GetProperty("page").GetInt32() == 2 && r.GetProperty("per_page").GetInt32() == 25, "page/per_page");
        Check(r.GetProperty("instrument").GetString() == "drums" && r.GetProperty("drumType").GetString() == "fourLanePro", "instrument/drumType");
        Check(r.GetProperty("drumsReviewed").GetBoolean() == false, "drumsReviewed sent false by default");
        Check(r.GetProperty("sort").GetProperty("type").GetString() == "length" && r.GetProperty("sort").GetProperty("direction").GetString() == "desc", "sort");
        Check(r.GetProperty("source").GetString() == "api", "source api");
        var empty = new SearchQuery { Instrument = "guitar", DrumType = "fiveLane" }.ToJson();
        Check(empty.Contains("\"search\":\"*\"") && empty.Contains("\"drumType\":null") && empty.Contains("\"sort\":null"), "defaults: " + empty);

        const string sample = """
        {"found":2,"out_of":2,"page":1,"search_time_ms":5,"data":[
         {"chartId":7,"groupId":-7,"md5":"0123456789abcdef0123456789abcdef","name":"N","artist":"A","album":"Al","charter":"C",
          "song_length":245000,"hasVideoBackground":true,"diff_guitar":4,"diff_drums":5,"diff_vocals":2,"diff_bass":-1,
          "notesData":{"instruments":["guitar","drums"],"drumType":1,"hasVocals":true,
            "noteCounts":[{"instrument":"guitar","difficulty":"expert","count":10},{"instrument":"guitar","difficulty":"easy","count":3},
                          {"instrument":"drums","difficulty":"expert","count":5},{"instrument":"drums","difficulty":"hard","count":0}]}},
         {"chartId":8,"name":null,"unknownField":{"x":1}}]}
        """;
        var res = SearchResult.Parse(sample);
        Check(res.Found == 2 && res.Charts.Count == 2, "parsed 2 charts");
        var c = res.Charts[0];
        Check(c.LengthText == "4:05", "length text " + c.LengthText);
        Check(c.ProDrums && c.HasVocals, "pro drums + vocals");
        Check(c.PartsText() == "Guitar EX 4  |  Drums (pro) X 5  |  Vocals 2", "parts text: " + c.PartsText());
        Check(EncoreClient.DownloadUrl(c) == "https://files.enchor.us/0123456789abcdef0123456789abcdef_novideo.sng", "novideo url");
        Check(res.Charts[1].Name == null && res.Charts[1].PartsText() == "(no parts listed)", "sparse chart tolerated");

        var saved = Path.Combine(Path.GetTempPath(), "bpsb-scratch", "search.json");
        if (File.Exists(saved))
        {
            var real = SearchResult.Parse(File.ReadAllText(saved));
            Check(real.Charts.Count == 10 && real.Charts.All(x => x.Md5?.Length == 32), "real saved search response parses");
            Console.WriteLine("  real response sample: " + real.Charts[0].Name + " | " + real.Charts[0].PartsText());
        }
        else Console.WriteLine("  (no saved real search response; skipped)");
    }

    // ---------------------------------------------------------------- download queue (fake fetcher, no network)
    {
        var songs = NewDir("q-songs");
        var downloads = Path.Combine(songs, "Downloads");
        var temp = Path.Combine(scratch, "q-temp");
        var lib = new LibraryIndex();
        // a folder the user already has with the target name: must stay untouched
        var existing = Path.Combine(downloads, "Art - Song (Chr)");
        Directory.CreateDirectory(existing);
        File.WriteAllText(Path.Combine(existing, "mine.txt"), "user data");

        var good = BuildSng(Path.Combine(scratch, "q.sng"), new[] { new KeyValuePair<string, string>("name", "Song"), new KeyValuePair<string, string>("artist", "Art"), new KeyValuePair<string, string>("charter", "Chr") },
            new List<(string, byte[])> { ("notes.mid", Bytes(100)), ("song.ogg", Bytes(5000)) });
        var noNotes = BuildSng(Path.Combine(scratch, "q2.sng"), Array.Empty<KeyValuePair<string, string>>(), new List<(string, byte[])> { ("song.ogg", Bytes(10)) });
        var gate = new SemaphoreSlim(0);
        DownloadQueue.Fetcher fetch = async (chart, dest, progress, ct) =>
        {
            if (chart.Md5.StartsWith("f")) throw new BrowserException("simulated 404");
            if (chart.Md5.StartsWith("c")) { await gate.WaitAsync(ct); }
            var src = chart.Md5.StartsWith("e") ? noNotes : good;
            File.Copy(src, dest);
            progress(new FileInfo(dest).Length, new FileInfo(dest).Length);
        };
        var q = new DownloadQueue(fetch, () => downloads, () => lib, temp);
        ChartInfo Chart(char ch) => new() { Md5 = new string(ch, 32), Artist = "Art", Name = "Song", Charter = "Chr" };
        DownloadItem Wait(DownloadItem it)
        {
            for (int i = 0; i < 500 && !it.Finished; i++) Thread.Sleep(10);
            return it;
        }

        var a = Wait(q.Enqueue(Chart('a')));
        Check(a.State == DownloadState.Done, "download done: " + a.State + " " + a.Message);
        Check(Path.GetFileName(a.FinalFolder) == "Art - Song (Chr) (2)", "suffix when the folder exists: " + a.FinalFolder);
        Check(File.ReadAllText(Path.Combine(existing, "mine.txt")) == "user data" && Directory.GetFiles(existing).Length == 1, "existing folder untouched");
        Check(File.Exists(Path.Combine(a.FinalFolder, "song.ini")) && File.Exists(Path.Combine(a.FinalFolder, "notes.mid")) && File.Exists(Path.Combine(a.FinalFolder, LibraryIndex.SidecarName)), "installed files");
        Check(q.Completed.TryDequeue(out var done) && done == a, "completion reported");
        Check(lib.HasMd5(a.Chart.Md5) && lib.StatusOf(a.Chart) == LibraryStatus.InLibrary, "library updated");
        Check(q.Enqueue(Chart('a')) == a, "same chart is not queued twice");

        var again = new DownloadQueue(fetch, () => downloads, () => LibraryIndex.Scan(songs), temp);
        var s = Wait(again.Enqueue(Chart('a')));
        Check(s.State == DownloadState.Skipped, "already downloaded (sidecar) is skipped: " + s.State);

        var f = Wait(q.Enqueue(Chart('f')));
        Check(f.State == DownloadState.Failed && f.Message == "simulated 404", "fetch error shown: " + f.Message);
        var e = Wait(q.Enqueue(Chart('e')));
        Check(e.State == DownloadState.Failed && e.Message.Contains("no notes"), "chart without notes refused: " + e.Message);

        var b = Wait(q.Enqueue(Chart('b')));
        Check(Path.GetFileName(b.FinalFolder) == "Art - Song (Chr) (3)", "second copy gets (3): " + b.FinalFolder);

        var c1 = q.Enqueue(Chart('c'));
        var c2 = q.Enqueue(Chart('d'));
        Thread.Sleep(100);
        Check(c2.State == DownloadState.Queued, "one download at a time (second waits)");
        q.Cancel(c1);
        Wait(c1);
        Check(c1.State == DownloadState.Canceled, "cancel running download: " + c1.State);
        Wait(c2);
        Check(c2.State == DownloadState.Done, "queue continues after cancel: " + c2.State);
        Thread.Sleep(50);
        Check(!Directory.Exists(temp) || !Directory.EnumerateFileSystemEntries(temp).Any(), "temp folders cleaned up");
        Check(Directory.GetDirectories(downloads).Length == 4, "4 folders in Downloads (1 user + 3 new): " + Directory.GetDirectories(downloads).Length);

        var noSongs = new DownloadQueue(fetch, () => Path.Combine(scratch, "nowhere", "Downloads"), () => lib, temp);
        var m = Wait(noSongs.Enqueue(Chart('9')));
        Check(m.State == DownloadState.Failed && m.Message.Contains("Songs folder not found"), "missing songs folder reported: " + m.Message);
        Check(!Directory.Exists(Path.Combine(scratch, "nowhere")), "missing songs folder is not created");
    }

    // ---------------------------------------------------------------- the real file from the chart site
    {
        string real = args.Length > 0 ? args[0] : null;
        if (real == null)
        {
            var dl = Path.Combine(Path.GetTempPath(), "bpsb-scratch", "dl");
            if (Directory.Exists(dl)) real = Directory.GetFiles(dl, "*.sng").FirstOrDefault();
        }
        if (real != null && File.Exists(real))
        {
            Console.WriteLine("  real file: " + real);
            using (var fs = File.OpenRead(real))
            {
                var pkg = SngPackage.Read(fs);
                Console.WriteLine($"  {pkg.Metadata.Count} metadata pairs, files: {string.Join(", ", pkg.Files.Select(x => $"{x.Name} ({x.Length})"))}");
                Check(pkg.FileDataOffset + pkg.FileDataLength == (ulong)fs.Length, "real: data section ends at end of file");
            }
            var dest = Path.Combine(scratch, "real-out");
            var res = SngExtractor.Extract(real, dest);
            Check(res.HasNotes, "real: has notes");
            Check(res.Warnings.Count == 0, "real: no warnings: " + string.Join("; ", res.Warnings));
            var ini = LibraryIndex.ReadIni(Path.Combine(dest, "song.ini"));
            Check(ini.ContainsKey("name") && ini.ContainsKey("artist"), "real: song.ini has name and artist");
            Console.WriteLine($"  real song.ini: {ini.GetValueOrDefault("artist")} - {ini.GetValueOrDefault("name")} ({ini.GetValueOrDefault("charter")})");
            foreach (var file in Directory.GetFiles(dest))
            {
                var head = File.ReadAllBytes(file).Take(4).ToArray();
                switch (Path.GetExtension(file).ToLowerInvariant())
                {
                    case ".ogg": case ".opus": Check(Encoding.ASCII.GetString(head) == "OggS", "real: ogg header " + Path.GetFileName(file)); break;
                    case ".jpg": case ".jpeg": Check(head[0] == 0xFF && head[1] == 0xD8, "real: jpeg header"); break;
                    case ".png": Check(head[1] == 'P' && head[2] == 'N' && head[3] == 'G', "real: png header"); break;
                    case ".chart": Check(File.ReadAllText(file).TrimStart('﻿').StartsWith("[Song]"), "real: notes.chart text"); break;
                    case ".mid": Check(Encoding.ASCII.GetString(head) == "MThd", "real: midi header"); break;
                }
            }
            var fileMd5 = Convert.ToHexString(MD5.HashData(File.ReadAllBytes(real))).ToLowerInvariant();
            Console.WriteLine($"  file md5 {fileMd5} (the file server's ETag); scan-chart md5 of contents {SngExtractor.ChartMd5OfSng(real)}; site md5 {Path.GetFileNameWithoutExtension(real)}");
        }
        else Console.WriteLine("  (no real .sng available; skipped)");
    }
}
finally
{
    try { Directory.Delete(scratch, true); } catch { }
}

Console.WriteLine($"{pass} passed, {fail} failed");
return fail == 0 ? 0 : 1;
