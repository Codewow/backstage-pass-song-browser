using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace BackstagePass.SongBrowser.Core;

public sealed class ExtractResult
{
    public List<string> Files = new();      // relative paths written (song.ini included)
    public List<string> Warnings = new();
    public bool HasNotes;                   // notes.mid or notes.chart present
    public string Name, Artist, Charter;    // from the metadata
}

/// <summary>Turns a .sng into a normal song folder: every contained file plus a song.ini built from the metadata.</summary>
public static class SngExtractor
{
    /// <summary>Extracts <paramref name="sngPath"/> into <paramref name="destDir"/>, which must not exist yet or be empty.
    /// song.ini is written last, so an interrupted extraction never looks like a complete song to a scanner.</summary>
    public static ExtractResult Extract(string sngPath, string destDir, CancellationToken ct = default, Action<double> progress = null)
    {
        using var fs = new FileStream(sngPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
        var pkg = SngPackage.Read(fs);
        var res = new ExtractResult();
        Directory.CreateDirectory(destDir);
        if (Directory.EnumerateFileSystemEntries(destDir).Any()) throw new IOException("extraction folder is not empty: " + destDir);

        var meta = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var metaOrder = new List<string>();
        foreach (var (k, v) in pkg.Metadata)
        {
            if (!meta.ContainsKey(k)) metaOrder.Add(k);
            meta[k] = v;
        }
        meta.TryGetValue("name", out res.Name);
        meta.TryGetValue("artist", out res.Artist);
        meta.TryGetValue("charter", out res.Charter);

        ulong totalBytes = 0, doneBytes = 0;
        foreach (var f in pkg.Files) totalBytes += f.Length;
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        byte[] containedIni = null;
        string destFull = Path.GetFullPath(destDir);

        foreach (var e in pkg.Files)
        {
            ct.ThrowIfCancellationRequested();
            var rel = SafeRelativePath(e.Name);
            if (rel == null) { res.Warnings.Add($"skipped file with unsafe name '{e.Name}'"); continue; }
            if (rel.Equals("song.ini", StringComparison.OrdinalIgnoreCase))
            {
                // Reserved by the spec (metadata replaces it); keep it only if there is no metadata.
                containedIni = pkg.ReadFile(fs, e);
                continue;
            }
            if (!used.Add(rel)) { res.Warnings.Add($"skipped duplicate file '{e.Name}'"); continue; }
            var target = Path.GetFullPath(Path.Combine(destFull, rel.Replace('/', Path.DirectorySeparatorChar)));
            if (!target.StartsWith(destFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            { res.Warnings.Add($"skipped file outside the song folder '{e.Name}'"); continue; }
            Directory.CreateDirectory(Path.GetDirectoryName(target));
            using (var o = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16))
                pkg.CopyFile(fs, e, o, ct);
            res.Files.Add(rel);
            var lower = rel.ToLowerInvariant();
            if (lower == "notes.mid" || lower == "notes.chart") res.HasNotes = true;
            doneBytes += e.Length;
            progress?.Invoke(totalBytes == 0 ? 1 : (double)doneBytes / totalBytes);
        }

        var iniPath = Path.Combine(destFull, "song.ini");
        if (meta.Count > 0) File.WriteAllText(iniPath, BuildSongIni(metaOrder.Select(k => new KeyValuePair<string, string>(k, meta[k]))), new UTF8Encoding(false));
        else if (containedIni != null) File.WriteAllBytes(iniPath, containedIni);
        else File.WriteAllText(iniPath, BuildSongIni(Array.Empty<KeyValuePair<string, string>>()), new UTF8Encoding(false));
        res.Files.Add("song.ini");
        if (!res.HasNotes) res.Warnings.Add("the chart contains no notes.mid or notes.chart");
        return res;
    }

    /// <summary>song.ini text: a [song] section with one "key = value" line per metadata pair (same shape as the
    /// reference SngCli decoder). Characters the spec forbids in INI keys/values are dropped.</summary>
    public static string BuildSongIni(IEnumerable<KeyValuePair<string, string>> metadata)
    {
        var sb = new StringBuilder("[song]\r\n");
        foreach (var (k0, v0) in metadata)
        {
            var k = Clean(k0, true);
            if (k.Length == 0) continue;
            sb.Append(k).Append(" = ").Append(Clean(v0, false)).Append("\r\n");
        }
        return sb.ToString();
    }

    static string Clean(string s, bool key)
    {
        if (s == null) return "";
        var sb = new StringBuilder(s.Length);
        foreach (var c in s)
        {
            if (c == '\r' || c == '\n' || c == '\0') continue;
            if (key && (c == '=' || c == ';' || c == '[' || c == ']')) continue;
            sb.Append(c);
        }
        return sb.ToString().Trim();
    }

    static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM0", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT0", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    /// <summary>Validates a contained file name against the spec's file name rules ('/' separates folders).
    /// Returns the '/'-joined relative path, or null if any segment is unsafe.</summary>
    public static string SafeRelativePath(string name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > 255) return null;
        var segs = name.Split('/');
        foreach (var seg in segs)
        {
            if (seg.Length == 0 || seg.Contains("..") || seg.EndsWith(".") || seg.EndsWith(" ")) return null;
            foreach (var c in seg)
                if (c < 32 || c == 0x7f || "<>:\"\\|?*".IndexOf(c) >= 0) return null;
            var stem = seg.Split('.')[0];
            if (Reserved.Contains(stem)) return null;
        }
        return string.Join("/", segs);
    }

    /// <summary>The chart MD5 the way scan-chart (used by the chart site) computes it: files ordered by name
    /// (ordinal), MD5 over name bytes then contents of each.</summary>
    public static string ChartMd5(IEnumerable<(string Name, byte[] Data)> files)
    {
        using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        foreach (var f in files.OrderBy(f => f.Name, StringComparer.Ordinal))
        {
            md5.AppendData(Encoding.UTF8.GetBytes(f.Name));
            md5.AppendData(f.Data);
        }
        return Convert.ToHexString(md5.GetHashAndReset()).ToLowerInvariant();
    }

    /// <summary>scan-chart MD5 of a .sng's contained files (song.ini excluded, as stored in the container).</summary>
    public static string ChartMd5OfSng(string sngPath)
    {
        using var fs = File.OpenRead(sngPath);
        var pkg = SngPackage.Read(fs);
        return ChartMd5(pkg.Files.Select(e => (e.Name, pkg.ReadFile(fs, e))).ToList());
    }
}
