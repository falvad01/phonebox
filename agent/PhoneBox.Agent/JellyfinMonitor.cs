using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace PhoneBox.Agent;

/// <summary>
/// A film, an episode or a song as the phone gets it. <c>Title</c> is the series for an episode, with <c>Name</c> the
/// episode's own (for a song, the artist). <c>Poster</c> is the id to ask the agent's poster endpoint for (<c>Tag</c>
/// changes with the picture); null when there is none.
/// </summary>
public sealed record JellyfinItem(string Id, string Title, string? Name, int? Season, int? Episode, int? Year, double? Progress, string? Poster, string? Tag);

/// <summary>Something playing now. Times are in seconds; a live channel has no duration.</summary>
public sealed record JellyfinPlaying(JellyfinItem Item, string? User, string? Device, bool Paused, long? Position, long? Duration);

/// <summary>
/// The widget's answer. <c>State</c> is "off", "setup" (no usable address or key), "ok" or "error" with <c>ErrorKind</c>;
/// <c>UserError</c> says why the chosen user's two lists are empty: "none" chosen, or "unknown" to the server.
/// </summary>
public sealed record JellyfinSnapshot(string State, string? ErrorKind, string? UserError,
    IReadOnlyList<JellyfinPlaying> Playing, IReadOnlyList<JellyfinItem> Resume, IReadOnlyList<JellyfinItem> Latest);

public sealed record JellyfinUser(string Id, string Name);
/// <summary>The answer to Settings › Jellyfin › Connect: the server's users to pick from, or the kind of failure.</summary>
public sealed record JellyfinTestResult(bool Ok, string? ErrorKind, IReadOnlyList<JellyfinUser> Users);

/// <summary>
/// Reads a Jellyfin server for the Jellyfin widget: what is playing, what one chosen user can continue, and what was added
/// last. It only sends GET requests. Nothing is asked unless a phone asks for the widget's data while an enabled page shows
/// the widget, and then one read at a time, shared by every phone. Posters are fetched here too, only for the ids the last
/// read gave out. Failures are kept as a kind: their text can name the address.
/// </summary>
public sealed class JellyfinMonitor : IDisposable
{
    public const string WidgetType = "jellyfin";
    internal const int MaxItems = 12, MaxPlaying = 6, MaxUsers = 200;
    /// <summary>How many of the newest films and episodes are read to find <see cref="MaxItems"/> different titles: first a few, then more at once.</summary>
    internal const int LatestFirst = 100, LatestMore = 400;
    /// <summary>How long an answer is shared: what is playing moves, the lists hardly do.</summary>
    internal const long PlayingMs = 8_000, ListsMs = 60_000;
    private const int MaxJson = 8 * 1024 * 1024, MaxPoster = 2 * 1024 * 1024, MaxCachedPosters = 64;

    private sealed class JellyfinException(string kind) : Exception(kind) { public string Kind { get; } = kind; }

    private sealed record Settings(Uri Server, string Key, string? UserId);
    private sealed record Sections(bool Playing, bool Resume, bool Latest);
    /// <summary>What to read and from where: two reads with an equal one can share an answer.</summary>
    private sealed record Job(Settings Settings, Sections Sections);
    private sealed record Lists(Job Job, long At, IReadOnlyList<JellyfinItem> Resume, IReadOnlyList<JellyfinItem> Latest, string? UserError);
    private sealed record Read(Job Job, long At, JellyfinSnapshot Value);
    private sealed record PosterKey(Settings Settings, string Id, string? Tag);

    private readonly ConfigStore _config;
    private readonly ILogger<JellyfinMonitor> _log;
    private readonly HttpClient _http;
    private readonly Func<long> _now;
    private readonly TimeSpan _limit;
    private readonly SemaphoreSlim _gate = new(1, 1), _posterGate = new(3, 3);
    private readonly Lock _posterLock = new();
    private readonly Dictionary<PosterKey, (byte[] Data, string Type)> _posters = [];
    private volatile Read? _last;
    private volatile Lists? _lists;

    public JellyfinMonitor(ConfigStore config, ILogger<JellyfinMonitor> log) : this(config, log, NewHandler(Dns.GetHostAddressesAsync)) { }

    internal JellyfinMonitor(ConfigStore config, ILogger<JellyfinMonitor> log, HttpMessageHandler handler, Func<long>? now = null, TimeSpan? limit = null)
    {
        _config = config;
        _log = log;
        // the deadline of each read covers the body too, which HttpClient.Timeout does not
        _http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("PhoneBox/" + AppPaths.Version);
        _now = now ?? (() => Environment.TickCount64); // not the time of day: setting the clock back must not keep an old answer
        _limit = limit ?? TimeSpan.FromSeconds(8);
    }

    /// <summary>
    /// No redirects (one could carry the key to another host), no cookies, no proxy. Over http the key is readable on the
    /// way, so a name must resolve to a local address, checked on the address that is connected to; https goes anywhere,
    /// with the certificate checked as the system does.
    /// </summary>
    internal static SocketsHttpHandler NewHandler(Func<string, CancellationToken, Task<IPAddress[]>> resolve) => new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false,
        ConnectTimeout = TimeSpan.FromSeconds(5),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        AutomaticDecompression = DecompressionMethods.All,
        ConnectCallback = async (ctx, ct) =>
        {
            var host = ctx.DnsEndPoint.Host;
            List<IPAddress> addresses = ctx.InitialRequestMessage.RequestUri?.Scheme != "https" ? await KlipperMonitor.LocalAddressesAsync(host, resolve, ct)
                : IPAddress.TryParse(host, out var literal) ? [literal] : [.. await resolve(host, ct)];
            if (addresses.Count == 0) throw new SocketException((int)SocketError.HostNotFound);
            for (var i = 0; ; i++)
            {
                var socket = new Socket(addresses[i].AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    await socket.ConnectAsync(new IPEndPoint(addresses[i], ctx.DnsEndPoint.Port), ct);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch (SocketException) when (i < addresses.Count - 1) { socket.Dispose(); } // the next address
                catch { socket.Dispose(); throw; }
            }
        },
    };

    // ---------------------------------------------------------------- what the phone gets

    /// <summary>The sections the Jellyfin widgets on enabled pages show between them; null when there is no such widget.</summary>
    private static Sections? Wanted(AgentConfig c)
    {
        var widgets = c.Widgets(enabledPagesOnly: true).Where(w => w.Type == WidgetType).ToList();
        return widgets.Count == 0 ? null : new(widgets.Any(w => w.Bool("playing") != false),
            widgets.Any(w => w.Bool("resume") != false), widgets.Any(w => w.Bool("latest") != false));
    }

    private static JellyfinSnapshot Empty(string state, string? errorKind = null) => new(state, errorKind, null, [], [], []);

    /// <summary>What to read now, or null with the answer that says why nothing is.</summary>
    private Job? Current(out JellyfinSnapshot refused)
    {
        var c = _config.Get();
        refused = Empty("off");
        if (c.Jellyfin.Enabled && Wanted(c) is { } sections)
        {
            if (JellyfinConfig.ParseServer(c.Jellyfin.Url) is { } server && JellyfinConfig.UsableKey(c.Jellyfin.ApiKey))
                return new(new(server, c.Jellyfin.ApiKey!, c.Jellyfin.UserId), sections);
            refused = Empty("setup");
        }
        _last = null; // nothing of the server is kept once it is off or no widget shows it
        _lists = null;
        lock (_posterLock) _posters.Clear();
        return null;
    }

    public async Task<JellyfinSnapshot> Snapshot(CancellationToken ct)
    {
        if (Current(out var refused) is null) return refused;
        await _gate.WaitAsync(ct);
        try
        {
            // the settings can change while the server is read: that answer is dropped, and read once more for the new ones
            for (var attempt = 0; attempt < 2; attempt++)
            {
                if (Current(out refused) is not { } job) return refused;
                if (_last is { } last && last.Job == job && _now() - last.At < PlayingMs) return last.Value;
                var value = await ReadAll(job, ct);
                if (Current(out refused) is not { } after) return refused;
                if (after != job) continue;
                if (_last?.Value.State != value.State || _last?.Value.ErrorKind != value.ErrorKind)
                    _log.LogInformation("jellyfin: {State} {Kind}", value.State, value.ErrorKind ?? ""); // never the address
                _last = new(job, _now(), value);
                return value;
            }
            return Empty("error", "other");
        }
        finally { _gate.Release(); }
    }

    private async Task<JellyfinSnapshot> ReadAll(Job job, CancellationToken ct)
    {
        // one deadline for the whole read: a server that answers each call slowly must not outlast the phone's wait
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(_limit);
        try
        {
            var playing = job.Sections.Playing ? ReadPlaying(job.Settings, limit.Token) : Task.FromResult<List<JellyfinPlaying>>([]);
            var lists = ReadLists(job, limit.Token);
            await Task.WhenAll(playing, lists);
            return new("ok", null, lists.Result.UserError, playing.Result, lists.Result.Resume, lists.Result.Latest);
        }
        catch (Exception) when (ct.IsCancellationRequested) { throw new OperationCanceledException(ct); }
        catch (Exception e) { return Empty("error", KindOf(e, limit.Token)); }
    }

    private async Task<List<JellyfinPlaying>> ReadPlaying(Settings s, CancellationToken ct)
    {
        using var doc = await Json(s, "Sessions", ct);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) throw new JellyfinException("notJellyfin");
        var list = new List<JellyfinPlaying>();
        foreach (var session in doc.RootElement.EnumerateArray())
        {
            if (list.Count >= MaxPlaying) break;
            if (Prop(session, "NowPlayingItem") is not { } now || ItemOf(now) is not { } item) continue;
            var state = Prop(session, "PlayState");
            var duration = Seconds(now, "RunTimeTicks") is > 0 and var d ? d : (long?)null;
            var position = Seconds(state, "PositionTicks");
            var progress = duration is not null && position is not null ? Math.Min(100.0 * position.Value / duration.Value, 100) : (double?)null;
            list.Add(new(item with { Progress = progress }, Clean(Str(session, "UserName"), 60), Clean(Str(session, "DeviceName"), 60),
                Prop(state, "IsPaused") is { ValueKind: JsonValueKind.True }, position, duration));
        }
        return list;
    }

    private async Task<Lists> ReadLists(Job job, CancellationToken ct)
    {
        if (_lists is { } known && known.Job == job && _now() - known.At < ListsMs) return known;
        var (s, sections) = job;
        if (!sections.Resume && !sections.Latest) return new(job, _now(), [], [], null);
        if (s.UserId is null) return new(job, _now(), [], [], "none");
        try
        {
            var none = Task.FromResult<List<JellyfinItem>>([]);
            var resume = sections.Resume ? ReadResume(s, ct) : none;
            var latest = sections.Latest ? ReadLatest(s, ct) : none;
            await Task.WhenAll(resume, latest);
            return _lists = new(job, _now(), resume.Result, latest.Result, null);
        }
        // the server answers, it just has no such user: what is playing can still be shown
        catch (JellyfinException e) when (e.Kind == "noUser") { return _lists = new(job, _now(), [], [], "unknown"); }
    }

    /// <summary>What was started, then the next episodes. A series that was started is not listed again by its next episode.</summary>
    private async Task<List<JellyfinItem>> ReadResume(Settings s, CancellationToken ct)
    {
        var started = Items(s, $"Users/{s.UserId}/Items/Resume?MediaTypes=Video&Limit={MaxItems}", ct);
        var next = Items(s, $"Shows/NextUp?UserId={s.UserId}&Limit={MaxItems}", ct);
        await Task.WhenAll(started, next);
        var ids = started.Result.Select(i => i.Item.Id).ToHashSet();
        var series = started.Result.Select(i => i.Series).ToHashSet();
        return started.Result.Concat(next.Result.Where(i => !ids.Contains(i.Item.Id) && (i.Series is null || !series.Contains(i.Series))))
            .Select(i => i.Item).Take(MaxItems).ToList();
    }

    /// <summary>The films and episodes added last, only the newest episode of each series: a whole season added at once is one poster.</summary>
    private async Task<List<JellyfinItem>> ReadLatest(Settings s, CancellationToken ct)
    {
        var (items, count) = await Page(s, LatestPath(0, LatestFirst), ct);
        // a long series added at once can fill the first page by itself; the next page is asked only while the settings
        // are still the ones of this read, so nothing more goes to a server that was turned off or changed meanwhile
        if (count >= LatestFirst && Titles(items).Count() < MaxItems && Current(out _) is { } still && still.Settings == s) items.AddRange(await Items(s, LatestPath(LatestFirst, LatestMore), ct));
        return Titles(items).Select(i => i.Item with { Progress = null }).Take(MaxItems).ToList();

        static IEnumerable<(JellyfinItem Item, string? Series)> Titles(List<(JellyfinItem Item, string? Series)> all) => all.DistinctBy(i => i.Series ?? i.Item.Id);
        string LatestPath(int start, int limit) =>
            $"Users/{s.UserId}/Items?Recursive=true&SortBy=DateCreated&SortOrder=Descending&IncludeItemTypes=Movie,Episode&StartIndex={start}&Limit={limit}";
    }

    private async Task<List<(JellyfinItem Item, string? Series)>> Items(Settings s, string path, CancellationToken ct) => (await Page(s, path, ct)).Items;

    /// <summary>The usable items of an answer, and how many it had in all.</summary>
    private async Task<(List<(JellyfinItem Item, string? Series)> Items, int Count)> Page(Settings s, string path, CancellationToken ct)
    {
        using var doc = await Json(s, path, ct);
        if (Prop(doc.RootElement, "Items") is not { ValueKind: JsonValueKind.Array } items) throw new JellyfinException("notJellyfin");
        var list = new List<(JellyfinItem, string?)>();
        foreach (var node in items.EnumerateArray())
            // "Virtual": an episode Jellyfin knows about but has no file for
            if (Str(node, "LocationType") != "Virtual" && ItemOf(node) is { } item) list.Add((item, JellyfinConfig.CleanId(Str(node, "SeriesId"))));
        return (list, items.GetArrayLength());
    }

    private static JellyfinItem? ItemOf(JsonElement node)
    {
        if (JellyfinConfig.CleanId(Str(node, "Id")) is not { } id) return null;
        var name = Clean(Str(node, "Name"), 200);
        var series = Clean(Str(node, "SeriesName"), 200);
        var song = Str(node, "Type") == "Audio";
        // an episode shows its series' poster (its own picture is a wide still), a song without a picture its album's cover
        var (poster, tag) = Picture(Str(node, "SeriesId"), Str(node, "SeriesPrimaryImageTag"))
            ?? Picture(id, Str(Prop(node, "ImageTags"), "Primary"))
            ?? Picture(Str(node, "AlbumId"), Str(node, "AlbumPrimaryImageTag")) ?? (null, null);
        var played = Prop(Prop(node, "UserData"), "PlayedPercentage") is { ValueKind: JsonValueKind.Number } p && p.TryGetDouble(out var percent) && percent > 0
            ? Math.Min(percent, 100) : (double?)null;
        return series is not null
            ? new(id, series, name, Int(node, "ParentIndexNumber"), Int(node, "IndexNumber"), null, played, poster, tag)
            : new(id, name ?? "?", song ? Clean(Str(node, "AlbumArtist"), 200) : null, null, null, song ? null : Int(node, "ProductionYear"), played, poster, tag);
    }

    private static (string?, string?)? Picture(string? id, string? tag) =>
        JellyfinConfig.CleanId(id) is { } clean && tag is { Length: > 0 and <= 64 } && tag.All(char.IsAsciiLetterOrDigit) ? (clean, tag) : null;

    // ---------------------------------------------------------------- posters

    /// <summary>The poster of an id the last read gave out, scaled down by the server; null for any other id.</summary>
    public async Task<(byte[] Data, string Type)?> Poster(string? id, CancellationToken ct)
    {
        if (Current(out _) is not { } job || _last is not { } last || last.Job != job) return null;
        var item = last.Value.Playing.Select(p => p.Item).Concat(last.Value.Resume).Concat(last.Value.Latest).FirstOrDefault(i => i.Poster is not null && i.Poster == id);
        if (item is null) return null;
        var key = new PosterKey(job.Settings, item.Poster!, item.Tag);
        lock (_posterLock) if (_posters.TryGetValue(key, out var ready)) return ready; // one in memory doesn't wait for the server
        await _posterGate.WaitAsync(ct);
        try
        {
            if (!Same()) return null; // turned off or changed while it waited: nothing more is asked or served with the old settings
            lock (_posterLock) if (_posters.TryGetValue(key, out var kept)) return kept; // another phone fetched it meanwhile
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(_limit);
            var (data, type) = await Send(job.Settings, $"Items/{item.Poster}/Images/Primary?maxHeight=360&quality=85&tag={item.Tag}", MaxPoster, limit.Token);
            if (type is not ("image/jpeg" or "image/png" or "image/webp")) return null;
            lock (_posterLock)
            {
                if (!Same()) return null; // nor is a picture kept or shown that arrives after the cache was cleared
                if (_posters.Count >= MaxCachedPosters) _posters.Clear();
                _posters[key] = (data, type);
            }
            return (data, type);
        }
        catch (Exception) when (!ct.IsCancellationRequested) { return null; } // the widget keeps the title's initials
        finally { _posterGate.Release(); }

        bool Same() => Current(out _) is { } now && now.Settings == job.Settings;
    }

    // ---------------------------------------------------------------- settings page

    /// <summary>Settings › Jellyfin › Connect: the users of the server typed on the page, with the typed or the stored key.</summary>
    internal async Task<JellyfinTestResult> Test(JellyfinConfig? sent, CancellationToken ct)
    {
        if (sent is null || JellyfinConfig.ParseServer(sent.Url) is not { } server) return new(false, "config", []);
        if (JellyfinConfig.KeyFor(sent, _config.Get().Jellyfin) is not { } key) return new(false, "noKey", []);
        if (!JellyfinConfig.UsableKey(key)) return new(false, "auth", []);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(_limit);
        try
        {
            using var doc = await Json(new(server, key, null), "Users", limit.Token);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return new(false, "notJellyfin", []);
            var users = new List<JellyfinUser>();
            foreach (var u in doc.RootElement.EnumerateArray())
                if (users.Count < MaxUsers && JellyfinConfig.CleanId(Str(u, "Id")) is { } id && Clean(Str(u, "Name"), JellyfinConfig.MaxUserName) is { } name) users.Add(new(id, name));
            return new(true, null, users);
        }
        catch (Exception) when (ct.IsCancellationRequested) { throw new OperationCanceledException(ct); }
        catch (Exception e) { return new(false, KindOf(e, limit.Token), []); }
    }

    // ---------------------------------------------------------------- requests and answers

    private async Task<JsonDocument> Json(Settings s, string path, CancellationToken ct) => JsonDocument.Parse((await Send(s, path, MaxJson, ct)).Data);

    private async Task<(byte[] Data, string? Type)> Send(Settings s, string path, int max, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, new Uri(s.Server, path));
        // the header Jellyfin documents; X-Emby-Token and a key in the address are its older ways, on their way out
        req.Headers.TryAddWithoutValidation("Authorization", $"MediaBrowser Token=\"{s.Key}\"");
        using var res = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        var code = (int)res.StatusCode;
        if (code is 401 or 403) throw new JellyfinException("auth");
        if (code is 400 or 404) throw new JellyfinException(s.UserId is { } user && path.Contains(user) ? "noUser" : "notJellyfin");
        if (code is >= 300 and < 400) throw new JellyfinException("redirect");
        if (code is < 200 or >= 300) throw new JellyfinException("server");
        if (res.Content.Headers.ContentLength > max) throw new JellyfinException("other");
        await using var stream = await res.Content.ReadAsStreamAsync(ct);
        using var body = new MemoryStream();
        var chunk = new byte[16384];
        int n;
        while ((n = await stream.ReadAsync(chunk, ct)) > 0)
        {
            if (body.Length + n > max) throw new JellyfinException("other");
            body.Write(chunk, 0, n);
        }
        return (body.ToArray(), res.Content.Headers.ContentType?.MediaType?.ToLowerInvariant());
    }

    /// <summary>The kind of a failure, for the phone and the settings page; never its text, which can name the address.</summary>
    private static string KindOf(Exception e, CancellationToken limit)
    {
        if (e is JellyfinException j) return j.Kind;
        // the time ran out: whatever the stopped read threw, it is a timeout
        if (limit.IsCancellationRequested) return "timeout";
        if (e is JsonException) return "notJellyfin";
        for (var inner = e; inner is not null; inner = inner.InnerException) if (inner is KlipperMonitor.NotLocalException) return "notLocal";
        return WebsiteMonitor.ErrorKind(e);
    }

    // TryGetProperty throws on anything but an object: an answer of another shape has no such value
    private static JsonElement? Prop(JsonElement? o, string name) => o is { ValueKind: JsonValueKind.Object } x && x.TryGetProperty(name, out var v) ? v : null;
    private static string? Str(JsonElement? o, string name) => Prop(o, name) is { ValueKind: JsonValueKind.String } v ? v.GetString() : null;
    private static int? Int(JsonElement? o, string name) => Prop(o, name) is { ValueKind: JsonValueKind.Number } v && v.TryGetInt32(out var n) ? n : null;
    /// <summary>Jellyfin counts time in ticks of 100 ns.</summary>
    private static long? Seconds(JsonElement? o, string name) =>
        Prop(o, name) is { ValueKind: JsonValueKind.Number } v && v.TryGetInt64(out var t) && t >= 0 ? t / TimeSpan.TicksPerSecond : null;

    internal static string? Clean(string? text, int max)
    {
        var t = new string((text ?? "").Where(ch => !char.IsControl(ch)).ToArray()).Trim();
        return t.Length == 0 ? null : t.Length > max ? t[..max].TrimEnd() : t;
    }

    public void Dispose() { _http.Dispose(); _gate.Dispose(); _posterGate.Dispose(); }
}
