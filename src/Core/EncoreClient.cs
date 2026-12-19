using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace BackstagePass.SongBrowser.Core;

/// <summary>A user-facing failure (shown in the panel as is).</summary>
public sealed class BrowserException : Exception
{
    public BrowserException(string msg, Exception inner = null) : base(msg, inner) { }
}

public sealed class SearchQuery
{
    public string Text = "";
    public int Page = 1;
    public int PerPage = 25;
    public string Instrument;     // null = any; guitar, bass, rhythm, keys, drums, guitarcoop, guitarghl, ...
    public string Difficulty;     // null = any; expert, hard, medium, easy
    public string DrumType;       // with drums: fourLane, fourLanePro, fiveLane
    public bool DrumsReviewed;    // with drums: only reviewed drum charts (the API's default is true; we send false unless asked)
    public string SortType;       // null = relevance (newest first for "*")
    public bool SortDesc;

    /// <summary>The POST /v1/search body, per the API reference's "General search" section.</summary>
    public string ToJson()
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteString("search", string.IsNullOrWhiteSpace(Text) ? "*" : Text.Trim());
            w.WriteNumber("page", Math.Max(1, Page));
            w.WriteNumber("per_page", Math.Clamp(PerPage, 1, 100));
            if (Instrument != null) w.WriteString("instrument", Instrument); else w.WriteNull("instrument");
            if (Difficulty != null) w.WriteString("difficulty", Difficulty); else w.WriteNull("difficulty");
            if (Instrument == "drums" && DrumType != null) w.WriteString("drumType", DrumType); else w.WriteNull("drumType");
            w.WriteBoolean("drumsReviewed", Instrument == "drums" && DrumsReviewed);
            if (SortType != null)
            {
                w.WriteStartObject("sort");
                w.WriteString("type", SortType);
                w.WriteString("direction", SortDesc ? "desc" : "asc");
                w.WriteEndObject();
            }
            else w.WriteNull("sort");
            w.WriteString("source", "api");
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    public SearchQuery WithPage(int page)
    {
        var q = (SearchQuery)MemberwiseClone();
        q.Page = page;
        return q;
    }
}

/// <summary>
/// Client for the Chorus Encore API v1 (reference: docs.enchor.us, "Chorus Encore API"). Polite by construction:
/// one search in flight at a time, at least <see cref="MinSearchInterval"/> between searches, cached results,
/// 429/503 Retry-After (and X-Search-Backoff-Ms) honoured, 504 not retried, an honest User-Agent.
/// </summary>
public sealed class EncoreClient : IDisposable
{
    public const string ApiBase = "https://api.enchor.us/v1";
    /// <summary>File server base address (settable for local testing).</summary>
    public static string FilesBase = "https://files.enchor.us";
    public static readonly TimeSpan MinSearchInterval = TimeSpan.FromSeconds(1);
    static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(10);
    const int CacheMax = 64, MaxSearchRetries = 3;
    static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(30);

    readonly HttpClient _http;
    readonly SemaphoreSlim _searchGate = new(1, 1);
    readonly object _lock = new();
    readonly Dictionary<string, (DateTime At, SearchResult Result)> _cache = new();
    DateTime _lastSearch = DateTime.MinValue;
    DateTime _blockedUntil = DateTime.MinValue;   // set by 429 / exhausted rate-limit window

    public EncoreClient(string userAgent)
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            ConnectTimeout = TimeSpan.FromSeconds(20),
        };
        _http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd(userAgent);
    }

    public void Dispose() => _http.Dispose();

    public bool TryGetCached(SearchQuery q, out SearchResult r)
    {
        lock (_lock)
        {
            if (_cache.TryGetValue(q.ToJson(), out var c) && DateTime.UtcNow - c.At < CacheTtl) { r = c.Result; return true; }
        }
        r = null;
        return false;
    }

    public async Task<SearchResult> SearchAsync(SearchQuery q, CancellationToken ct)
    {
        var body = q.ToJson();
        if (TryGetCached(q, out var cached)) return cached;

        await _searchGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (TryGetCached(q, out cached)) return cached;
            var delay = TimeSpan.Zero;
            for (int attempt = 0; ; attempt++)
            {
                await WaitForTurn(ct).ConfigureAwait(false);
                if (delay > TimeSpan.Zero) await Task.Delay(delay, ct).ConfigureAwait(false);
                lock (_lock) _lastSearch = DateTime.UtcNow;

                using var req = new HttpRequestMessage(HttpMethod.Post, ApiBase + "/search")
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json"),
                };
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(30));
                HttpResponseMessage resp;
                try { resp = await _http.SendAsync(req, cts.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new BrowserException("The chart site did not answer in 30 s. Try again later."); }
                catch (HttpRequestException e) { throw new BrowserException("Could not reach the chart site: " + e.Message, e); }

                using (resp)
                {
                    NoteRateLimit(resp);
                    var code = (int)resp.StatusCode;
                    if (resp.IsSuccessStatusCode)
                    {
                        var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                        SearchResult result;
                        try { result = SearchResult.Parse(json); }
                        catch (JsonException e) { throw new BrowserException("The chart site sent a response this version can't read.", e); }
                        lock (_lock)
                        {
                            if (_cache.Count >= CacheMax)
                                foreach (var k in _cache.OrderBy(kv => kv.Value.At).Take(_cache.Count - CacheMax + 1).Select(kv => kv.Key).ToList()) _cache.Remove(k);
                            _cache[body] = (DateTime.UtcNow, result);
                        }
                        return result;
                    }
                    if (code == 429)
                    {
                        var wait = RetryAfter(resp) ?? TimeSpan.FromSeconds(30);
                        Block(wait);
                        throw new BrowserException($"The chart site asked us to slow down. Try again in {Math.Ceiling(wait.TotalSeconds)} s.");
                    }
                    if (code == 503 && attempt < MaxSearchRetries)
                    {
                        // Busy: wait at least what it asks, and longer after each further 503.
                        var asked = RetryAfter(resp) ?? TimeSpan.Zero;
                        var doubling = TimeSpan.FromSeconds(Math.Pow(2, attempt));
                        delay = asked > doubling ? asked : doubling;
                        if (delay > MaxBackoff) throw new BrowserException("The chart site is busy. Try again in a minute.");
                        continue;
                    }
                    if (code == 503) throw new BrowserException("The chart site is busy. Try again in a minute.");
                    if (code == 504) throw new BrowserException("That search took too long on the server. Try more specific words.");
                    if (code == 400)
                    {
                        var msg = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                        throw new BrowserException("The chart site rejected the search: " + ParseBadRequest(msg));
                    }
                    throw new BrowserException($"Search failed: HTTP {code} {resp.ReasonPhrase}");
                }
            }
        }
        finally { _searchGate.Release(); }
    }

    async Task WaitForTurn(CancellationToken ct)
    {
        TimeSpan wait;
        lock (_lock)
        {
            var now = DateTime.UtcNow;
            if (_blockedUntil > now)
            {
                var left = _blockedUntil - now;
                if (left > MaxBackoff) throw new BrowserException($"Rate limited by the chart site. Try again in {Math.Ceiling(left.TotalSeconds)} s.");
                wait = left;
            }
            else wait = _lastSearch + MinSearchInterval - now;
        }
        if (wait > TimeSpan.Zero) await Task.Delay(wait, ct).ConfigureAwait(false);
    }

    void Block(TimeSpan wait)
    {
        lock (_lock) { var until = DateTime.UtcNow + wait; if (until > _blockedUntil) _blockedUntil = until; }
    }

    /// <summary>When the 50-requests-per-30-s window is used up, hold further requests until it resets.</summary>
    void NoteRateLimit(HttpResponseMessage resp)
    {
        if (Header(resp, "X-RateLimit-Remaining") is string rem && int.TryParse(rem, out var left) && left <= 1
            && Header(resp, "X-RateLimit-Reset") is string reset && long.TryParse(reset, out var epoch))
        {
            var until = DateTimeOffset.FromUnixTimeSeconds(epoch).UtcDateTime;
            var wait = until - DateTime.UtcNow;
            if (wait > TimeSpan.Zero && wait <= TimeSpan.FromSeconds(60)) Block(wait);
        }
    }

    static string Header(HttpResponseMessage r, string name) =>
        r.Headers.TryGetValues(name, out var v) ? v.FirstOrDefault() : null;

    /// <summary>X-Search-Backoff-Ms (ms) or Retry-After (seconds or date).</summary>
    static TimeSpan? RetryAfter(HttpResponseMessage r)
    {
        if (Header(r, "X-Search-Backoff-Ms") is string ms && double.TryParse(ms, NumberStyles.Float, CultureInfo.InvariantCulture, out var m) && m > 0)
            return TimeSpan.FromMilliseconds(m);
        var ra = r.Headers.RetryAfter;
        if (ra?.Delta is TimeSpan d && d > TimeSpan.Zero) return d;
        if (ra?.Date is DateTimeOffset at && at > DateTimeOffset.UtcNow) return at - DateTimeOffset.UtcNow;
        return null;
    }

    static string ParseBadRequest(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("message", out var m))
            {
                if (m.ValueKind == JsonValueKind.String) return m.GetString();
                if (m.ValueKind == JsonValueKind.Array)
                    return string.Join("; ", m.EnumerateArray().Select(x =>
                        x.ValueKind == JsonValueKind.Object && x.TryGetProperty("message", out var mm) ? mm.GetString() : x.ToString()));
            }
        }
        catch { }
        return body.Length > 200 ? body.Substring(0, 200) : body;
    }

    /// <summary>The chart's .sng address. Charts with a background video have a smaller "_novideo" copy; the game
    /// has no use for the video, so that copy is preferred.</summary>
    public static string DownloadUrl(ChartInfo c) => $"{FilesBase}/{c.Md5}{(c.HasVideoBackground ? "_novideo" : "")}.sng";

    static bool IsMd5(string s) => s != null && s.Length == 32 && s.All(Uri.IsHexDigit);

    /// <summary>Downloads the chart's .sng to <paramref name="destFile"/> (created new). Verifies the byte count
    /// against Content-Length and, when the file server's ETag is a plain MD5 (single-part object), the MD5 of the
    /// bytes. Retries once after a 429/503 if the requested wait is short.</summary>
    public async Task DownloadSngAsync(ChartInfo c, string destFile, Action<long, long> progress, CancellationToken ct)
    {
        if (!IsMd5(c.Md5)) throw new BrowserException("This result has no valid chart hash, so it can't be downloaded.");
        var url = DownloadUrl(c);
        for (int attempt = 0; ; attempt++)
        {
            lock (_lock)
            {
                var left = _blockedUntil - DateTime.UtcNow;
                if (left > MaxBackoff) throw new BrowserException($"Rate limited by the chart site. Try again in {Math.Ceiling(left.TotalSeconds)} s.");
            }
            await WaitBlocked(ct).ConfigureAwait(false);

            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            HttpResponseMessage resp;
            using (var headCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                headCts.CancelAfter(TimeSpan.FromSeconds(30));
                try { resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, headCts.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new BrowserException("The file server did not answer in 30 s."); }
                catch (HttpRequestException e) { throw new BrowserException("Could not reach the file server: " + e.Message, e); }
            }
            using (resp)
            {
                var code = (int)resp.StatusCode;
                if ((code == 429 || code == 503) && attempt == 0)
                {
                    var wait = RetryAfter(resp) ?? TimeSpan.FromSeconds(code == 429 ? 30 : 5);
                    if (code == 429) Block(wait);
                    if (wait <= MaxBackoff) { await Task.Delay(wait, ct).ConfigureAwait(false); continue; }
                }
                if (code == 429) throw new BrowserException("The file server asked us to slow down. Try again later.");
                if (code == 404) throw new BrowserException("The chart file is no longer on the server (404).");
                if (!resp.IsSuccessStatusCode) throw new BrowserException($"Download failed: HTTP {code} {resp.ReasonPhrase}");

                long expected = resp.Content.Headers.ContentLength ?? -1;
                var etag = resp.Headers.ETag?.Tag?.Trim('"');
                using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
                long got = 0;
                using (var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
                using (var dst = new FileStream(destFile, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16))
                {
                    var buf = new byte[1 << 16];
                    using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    while (true)
                    {
                        stall.CancelAfter(TimeSpan.FromSeconds(60));
                        int n;
                        try { n = await src.ReadAsync(buf.AsMemory(0, buf.Length), stall.Token).ConfigureAwait(false); }
                        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new BrowserException("The download stalled for 60 s."); }
                        catch (IOException e) { throw new BrowserException("The download was interrupted: " + e.Message, e); }
                        if (n <= 0) break;
                        await dst.WriteAsync(buf.AsMemory(0, n), ct).ConfigureAwait(false);
                        md5.AppendData(buf, 0, n);
                        got += n;
                        progress?.Invoke(got, expected);
                    }
                }
                if (expected >= 0 && got != expected) throw new BrowserException($"Download incomplete ({got} of {expected} bytes).");
                if (IsMd5(etag))
                {
                    var actual = Convert.ToHexString(md5.GetHashAndReset()).ToLowerInvariant();
                    if (!actual.Equals(etag, StringComparison.OrdinalIgnoreCase))
                        throw new BrowserException("The downloaded file is corrupt (checksum mismatch).");
                }
                return;
            }
        }
    }

    async Task WaitBlocked(CancellationToken ct)
    {
        TimeSpan wait;
        lock (_lock) wait = _blockedUntil - DateTime.UtcNow;
        if (wait > TimeSpan.Zero) await Task.Delay(wait, ct).ConfigureAwait(false);
    }
}
