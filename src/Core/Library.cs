using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace BackstagePass.SongBrowser.Core;

public enum LibraryStatus { NotInLibrary, Similar, InLibrary }

/// <summary>
/// What the user already has. A chart counts as in the library when a folder this plugin downloaded records its
/// chart MD5 (the site's MD5 is computed over the original upload's files, so it can't be recomputed from an
/// installed folder), or when a song.ini has the same normalized artist + title + charter. Same artist + title with
/// another charter is "similar".
/// </summary>
public sealed class LibraryIndex
{
    public const string SidecarName = "songbrowser.json";

    readonly object _lock = new();
    readonly HashSet<string> _md5 = new(StringComparer.OrdinalIgnoreCase);
    readonly HashSet<string> _exact = new();
    readonly HashSet<string> _loose = new();
    public int SongCount { get; private set; }

    public static string ExactKey(string artist, string name, string charter) => TextUtil.Normalize(artist) + "|" + TextUtil.Normalize(name) + "|" + TextUtil.Normalize(charter);
    public static string LooseKey(string artist, string name) => TextUtil.Normalize(artist) + "|" + TextUtil.Normalize(name);

    /// <summary>Scans <paramref name="root"/> recursively for song.ini files (read only). Safe to call off the main thread.</summary>
    public static LibraryIndex Scan(string root, CancellationToken ct = default, Action<int> progress = null, Action<string> log = null)
    {
        var idx = new LibraryIndex();
        if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) return idx;
        var opts = new EnumerationOptions { RecurseSubdirectories = true, MatchCasing = MatchCasing.CaseInsensitive, IgnoreInaccessible = true };
        int n = 0;
        foreach (var ini in Directory.EnumerateFiles(root, "song.ini", opts))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var d = ReadIni(ini);
                d.TryGetValue("artist", out var artist);
                d.TryGetValue("name", out var name);
                if (!d.TryGetValue("charter", out var charter)) d.TryGetValue("frets", out charter);
                string md5 = null;
                var side = Path.Combine(Path.GetDirectoryName(ini), SidecarName);
                if (File.Exists(side)) md5 = ReadSidecarMd5(side);
                idx.Add(artist, name, charter, md5);
            }
            catch (Exception e) { log?.Invoke($"skipping {ini}: {e.Message}"); }
            if (++n % 50 == 0) progress?.Invoke(n);
        }
        progress?.Invoke(n);
        return idx;
    }

    public void Add(string artist, string name, string charter, string md5)
    {
        lock (_lock)
        {
            SongCount++;
            if (!string.IsNullOrEmpty(md5)) _md5.Add(md5);
            if (!string.IsNullOrEmpty(TextUtil.Normalize(name)))
            {
                _exact.Add(ExactKey(artist, name, charter));
                _loose.Add(LooseKey(artist, name));
            }
        }
    }

    public LibraryStatus StatusOf(ChartInfo c)
    {
        lock (_lock)
        {
            if (c.Md5 != null && _md5.Contains(c.Md5)) return LibraryStatus.InLibrary;
            if (_exact.Contains(ExactKey(c.Artist, c.Name, c.Charter))) return LibraryStatus.InLibrary;
            if (_loose.Contains(LooseKey(c.Artist, c.Name))) return LibraryStatus.Similar;
            return LibraryStatus.NotInLibrary;
        }
    }

    public bool HasMd5(string md5) { lock (_lock) return md5 != null && _md5.Contains(md5); }

    /// <summary>Reads the [song] section (keys lowercased), the same way the loader does.</summary>
    public static Dictionary<string, string> ReadIni(string path)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        bool inSong = false;
        foreach (var raw in File.ReadLines(path))
        {
            var line = raw.Trim();
            if (line.StartsWith("[")) { inSong = line.Equals("[song]", StringComparison.OrdinalIgnoreCase); continue; }
            if (!inSong) continue;
            int eq = line.IndexOf('=');
            if (eq <= 0) continue;
            d[line.Substring(0, eq).Trim()] = line.Substring(eq + 1).Trim();
        }
        return d;
    }

    public static string SidecarJson(ChartInfo c, string url)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
        {
            w.WriteStartObject();
            w.WriteString("source", "Chorus Encore");
            w.WriteString("md5", c.Md5);
            w.WriteNumber("chartId", c.ChartId);
            if (c.ChartHash != null) w.WriteString("chartHash", c.ChartHash);
            w.WriteString("url", url);
            w.WriteString("downloaded", DateTime.UtcNow.ToString("o"));
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    static string ReadSidecarMd5(string path)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            return doc.RootElement.TryGetProperty("md5", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
        }
        catch { return null; }
    }
}

public static class FolderNames
{
    static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9", "COM0", "LPT0",
    };

    /// <summary>A safe single folder name: no tags, path or wildcard characters, control characters, trailing dots or
    /// spaces, nor a reserved device name; at most <paramref name="max"/> characters.</summary>
    public static string Sanitize(string s, int max = 100)
    {
        s = TextUtil.StripTags(s ?? "");
        var sb = new StringBuilder(s.Length);
        foreach (var c in s)
        {
            if (c < 32 || c == 0x7f) continue;
            if ("<>:\"/\\|?*".IndexOf(c) >= 0) { sb.Append(c == ':' ? " -" : "_"); continue; }
            sb.Append(c);
        }
        var r = System.Text.RegularExpressions.Regex.Replace(sb.ToString(), @"\s+", " ").Trim();
        if (r.Length > max) r = r.Substring(0, max).Trim();
        r = r.TrimEnd('.', ' ');
        r = r.TrimStart('.', ' ');
        if (r.Length == 0 || r == ".") r = "Chart";
        if (Reserved.Contains(r.Split('.')[0])) r = "_" + r;
        return r;
    }

    /// <summary>A folder path under <paramref name="parent"/> that does not exist yet: "name", "name (2)", "name (3)"...</summary>
    public static string Unique(string parent, string name)
    {
        var p = Path.Combine(parent, name);
        for (int i = 2; Directory.Exists(p) || File.Exists(p); i++)
        {
            if (i > 999) throw new IOException("too many folders named " + name);
            p = Path.Combine(parent, $"{name} ({i})");
        }
        return p;
    }
}
