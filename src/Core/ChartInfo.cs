using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace BackstagePass.SongBrowser.Core;

/// <summary>One chart from a Chorus Encore search result (only the fields the API reference documents as stable,
/// plus notesData, which it documents as "what scan-chart found").</summary>
public sealed class ChartInfo
{
    public long ChartId;
    public long GroupId;
    public string Md5;
    public string ChartHash;
    public string Name, Artist, Album, Genre, Year, Charter;
    public long SongLengthMs;
    public bool HasVideoBackground;
    public string AlbumArtMd5;
    public string ModifiedTime;
    /// <summary>diff_* ratings keyed by instrument ("guitar", "bass", "rhythm", "keys", "drums", "vocals", ...); -1 = none.</summary>
    public Dictionary<string, int> Diffs = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Charted instruments from notesData.instruments.</summary>
    public List<string> Instruments = new();
    /// <summary>Difficulties per instrument from notesData.noteCounts ("expert", "hard", ...).</summary>
    public Dictionary<string, HashSet<string>> Difficulties = new(StringComparer.OrdinalIgnoreCase);
    public int? DrumType;        // scan-chart: 0 fourLane, 1 fourLanePro, 2 fiveLane
    public bool HasVocals, HasLyrics;

    public bool ProDrums => DrumType == 1;
    public bool FiveLaneDrums => DrumType == 2;

    /// <summary>"Artist - Title (Charter)", the download folder name before sanitizing.</summary>
    public string FolderTitle => $"{Fallback(Artist, "Unknown Artist")} - {Fallback(Name, "Unknown Song")} ({Fallback(Charter, "Unknown Charter")})";

    static string Fallback(string s, string d) => string.IsNullOrWhiteSpace(TextUtil.StripTags(s)) ? d : TextUtil.StripTags(s).Trim();

    public string LengthText
    {
        get
        {
            if (SongLengthMs <= 0) return "?:??";
            var t = TimeSpan.FromMilliseconds(SongLengthMs);
            return t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes}:{t.Seconds:00}";
        }
    }

    static readonly (string Key, string Label)[] ShownInstruments =
    {
        ("guitar", "Guitar"), ("bass", "Bass"), ("rhythm", "Rhythm"), ("keys", "Keys"), ("drums", "Drums"),
        ("guitarcoop", "Co-op"), ("guitarghl", "GHL Guitar"), ("bassghl", "GHL Bass"),
    };

    /// <summary>Compact parts summary such as "Guitar EMHX 4 | Drums (pro) X 5 | Vocals".</summary>
    public string PartsText()
    {
        var parts = new List<string>();
        foreach (var (key, label) in ShownInstruments)
        {
            if (!Instruments.Contains(key, StringComparer.OrdinalIgnoreCase)) continue;
            var sb = new StringBuilder(label);
            if (key == "drums") sb.Append(ProDrums ? " (pro)" : FiveLaneDrums ? " (5-lane)" : "");
            if (Difficulties.TryGetValue(key, out var ds) && ds.Count > 0)
            {
                sb.Append(' ');
                foreach (var (d, letter) in new[] { ("easy", 'E'), ("medium", 'M'), ("hard", 'H'), ("expert", 'X') })
                    if (ds.Contains(d)) sb.Append(letter);
            }
            var dk = key == "guitarcoop" ? "guitar_coop" : key;
            if (Diffs.TryGetValue(dk, out var rating) && rating >= 0) sb.Append(' ').Append(rating);
            parts.Add(sb.ToString());
        }
        if (HasVocals) parts.Add(Diffs.TryGetValue("vocals", out var v) && v >= 0 ? $"Vocals {v}" : "Vocals");
        return parts.Count == 0 ? "(no parts listed)" : string.Join("  |  ", parts);
    }

    public static ChartInfo FromJson(JsonElement e)
    {
        var c = new ChartInfo
        {
            ChartId = Long(e, "chartId"),
            GroupId = Long(e, "groupId"),
            Md5 = Str(e, "md5"),
            ChartHash = Str(e, "chartHash"),
            Name = Str(e, "name"),
            Artist = Str(e, "artist"),
            Album = Str(e, "album"),
            Genre = Str(e, "genre"),
            Year = Str(e, "year"),
            Charter = Str(e, "charter"),
            SongLengthMs = Long(e, "song_length"),
            HasVideoBackground = Bool(e, "hasVideoBackground"),
            AlbumArtMd5 = Str(e, "albumArtMd5"),
            ModifiedTime = Str(e, "modifiedTime"),
        };
        foreach (var p in e.EnumerateObject())
            if (p.Name.StartsWith("diff_", StringComparison.Ordinal) && p.Value.ValueKind == JsonValueKind.Number && p.Value.TryGetInt32(out var d))
                c.Diffs[p.Name.Substring(5)] = d;
        if (e.TryGetProperty("notesData", out var nd) && nd.ValueKind == JsonValueKind.Object)
        {
            if (nd.TryGetProperty("instruments", out var ins) && ins.ValueKind == JsonValueKind.Array)
                foreach (var i in ins.EnumerateArray()) if (i.ValueKind == JsonValueKind.String) c.Instruments.Add(i.GetString());
            if (nd.TryGetProperty("drumType", out var dt) && dt.ValueKind == JsonValueKind.Number) c.DrumType = dt.GetInt32();
            c.HasVocals = Bool(nd, "hasVocals");
            c.HasLyrics = Bool(nd, "hasLyrics");
            if (nd.TryGetProperty("noteCounts", out var nc) && nc.ValueKind == JsonValueKind.Array)
                foreach (var n in nc.EnumerateArray())
                {
                    var inst = Str(n, "instrument"); var diff = Str(n, "difficulty");
                    if (inst == null || diff == null || Long(n, "count") <= 0) continue;
                    if (!c.Difficulties.TryGetValue(inst, out var set)) c.Difficulties[inst] = set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    set.Add(diff);
                }
        }
        return c;
    }

    static string Str(JsonElement e, string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    static long Long(JsonElement e, string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var l) ? l : 0;
    static bool Bool(JsonElement e, string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.True;
}

public sealed class SearchResult
{
    public List<ChartInfo> Charts = new();
    public int Found;      // groups matched
    public int OutOf;      // charts matched
    public int Page;

    public static SearchResult Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var r = new SearchResult();
        if (root.TryGetProperty("found", out var f) && f.ValueKind == JsonValueKind.Number) r.Found = f.GetInt32();
        if (root.TryGetProperty("out_of", out var o) && o.ValueKind == JsonValueKind.Number) r.OutOf = o.GetInt32();
        if (root.TryGetProperty("page", out var p) && p.ValueKind == JsonValueKind.Number) r.Page = p.GetInt32();
        if (root.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.Array)
            foreach (var c in d.EnumerateArray())
                if (c.ValueKind == JsonValueKind.Object) r.Charts.Add(ChartInfo.FromJson(c));
        return r;
    }
}

public static class TextUtil
{
    static readonly System.Text.RegularExpressions.Regex Tags = new("<[^>]*>", System.Text.RegularExpressions.RegexOptions.Compiled);
    public static string StripTags(string s) => s == null ? null : Tags.Replace(s, "");

    /// <summary>Lowercase letters and digits only (tags stripped), for loose artist/title/charter matching.</summary>
    public static string Normalize(string s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        s = StripTags(s).Replace("&", " and ").Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(s.Length);
        foreach (var ch in s)
        {
            var cat = System.Globalization.CharUnicodeInfo.GetUnicodeCategory(ch);
            if (cat == System.Globalization.UnicodeCategory.NonSpacingMark) continue;
            if (char.IsLetterOrDigit(ch)) sb.Append(char.ToLowerInvariant(ch));
        }
        return sb.ToString();
    }
}
