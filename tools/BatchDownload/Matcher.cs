using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using BackstagePass.SongBrowser.Core;

namespace BackstagePass.SongBrowser.Batch;

public sealed record Wanted(string Artist, string Title)
{
    public string Key => Matcher.ArtistKey(Artist) + "|" + Matcher.TitleKey(Title);
}

/// <summary>Parses the song list and decides which search result (if any) is a confident match.</summary>
public static class Matcher
{
    static readonly Regex Brackets = new(@"\s*[\(\[][^\)\]]*[\)\]]", RegexOptions.Compiled);
    static readonly Regex Suffix = new(@"\s+-\s+(radio edit|single version|remaster(ed)?( \d{4})?|\d{4} remaster(ed)?|live|acoustic|edit|mono|stereo|original mix|album version)\b.*$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>"Artist - Title" per line; lines without an artist (" - Title") get Artist = "".</summary>
    public static List<Wanted> Parse(IEnumerable<string> lines)
    {
        var list = new List<Wanted>();
        var seen = new HashSet<string>();
        foreach (var raw in lines)
        {
            var line = raw.TrimEnd();
            if (line.Length == 0 || line.StartsWith("Missing from", StringComparison.OrdinalIgnoreCase)) continue;
            string artist, title;
            if (line.TrimStart().StartsWith("- ")) { artist = ""; title = line.TrimStart().Substring(2).Trim(); }
            else
            {
                int i = line.IndexOf(" - ", StringComparison.Ordinal);
                if (i <= 0) continue;
                artist = line.Substring(0, i).Trim(); title = line.Substring(i + 3).Trim();
            }
            if (title.Length == 0) continue;
            var w = new Wanted(artist, title);
            if (seen.Add(w.Key)) list.Add(w);
        }
        return list;
    }

    public static string ArtistKey(string a)
    {
        var n = TextUtil.Normalize(a);
        return n.StartsWith("the") && n.Length > 6 ? n.Substring(3) : n;
    }

    public static string TitleKey(string t) => TextUtil.Normalize(t);
    public static string BareTitleKey(string t) => TextUtil.Normalize(Suffix.Replace(Brackets.Replace(t ?? "", ""), ""));

    /// <summary>Text sent to the search: artist plus the title without bracketed notes.</summary>
    public static string SearchText(Wanted w)
    {
        var t = Suffix.Replace(Brackets.Replace(w.Title, ""), "").Trim();
        if (t.Length == 0) t = w.Title;
        return (w.Artist + " " + t).Trim();
    }

    public static string TitleSearchText(Wanted w)
    {
        var t = Suffix.Replace(Brackets.Replace(w.Title, ""), "").Trim();
        return t.Length == 0 ? w.Title : t;
    }

    public static bool ArtistMatches(string want, string got)
    {
        var a = ArtistKey(want); var b = ArtistKey(got);
        if (a.Length == 0 || b.Length == 0) return false;
        return a == b || (Math.Min(a.Length, b.Length) >= 5 && (a.Contains(b) || b.Contains(a)));
    }

    public static bool TitleMatches(string want, string got)
    {
        var a = TitleKey(want); var b = TitleKey(got);
        if (a.Length > 0 && a == b) return true;
        var ba = BareTitleKey(want); var bb = BareTitleKey(got);
        return ba.Length > 0 && ba == bb;
    }

    /// <summary>Best confident match: artist and title must match; prefers more instruments, vocals, then newest.</summary>
    public static ChartInfo Pick(Wanted w, IEnumerable<ChartInfo> results)
    {
        if (string.IsNullOrEmpty(w.Artist)) return null;   // title alone is too ambiguous
        return results
            .Where(c => ArtistMatches(w.Artist, c.Artist) && TitleMatches(w.Title, c.Name) && !string.IsNullOrEmpty(c.Md5))
            .OrderByDescending(c => (TitleKey(w.Title) == TitleKey(c.Name) ? 100 : 0) + c.Diffs.Count * 10 + (c.HasVocals ? 5 : 0))
            .ThenByDescending(c => c.ModifiedTime ?? "")
            .FirstOrDefault();
    }
}
