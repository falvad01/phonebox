using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using PhoneBox.Agent;
using Xunit;

/// <summary>The Jellyfin widget's reader, against made-up answers in the shape Jellyfin 10.11 gives.</summary>
public sealed class JellyfinTests
{
    private const string Key = "0123456789abcdef0123456789abcdef", Url = "https://jellyfin.example.test/media";
    private static string Id(int n) => n.ToString("x32");
    private static readonly string User = Id(0xABC);

    private sealed class Recorder : ILogger<JellyfinMonitor>
    {
        public readonly StringBuilder Text = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? e, Func<TState, Exception?, string> format) => Text.AppendLine(format(state, e) + e);
    }

    private sealed class Fixture : HttpMessageHandler
    {
        private static int _writes;
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "phonebox-jellyfin-" + Guid.NewGuid().ToString("N"));
        public readonly ConfigStore Config;
        public readonly List<(HttpMethod Method, Uri Uri, string? Auth)> Calls = [];
        public readonly Recorder Log = new();
        public readonly JellyfinMonitor Monitor;
        public long Clock = 1_000_000;
        public string Sessions = "[]", Resume = """{"Items":[]}""", NextUp = """{"Items":[]}""", Latest = """{"Items":[]}""";
        public Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage?>>? Override;

        public Fixture(object? options = null, string url = Url, string? userId = null, bool enabled = true, bool page = true, TimeSpan? limit = null)
        {
            Directory.CreateDirectory(_dir);
            Write(options, url, userId ?? User, enabled, page);
            Config = new ConfigStore(Path.Combine(_dir, "config.json"));
            Monitor = new(Config, Log, this, () => Clock, limit);
        }

        public void Write(object? options = null, string url = Url, string userId = "", bool enabled = true, bool page = true, string key = Key)
        {
            var path = Path.Combine(_dir, "config.json");
            File.WriteAllText(path, JsonSerializer.Serialize(new
            {
                jellyfin = new { enabled, url, apiKey = key, userId, userName = "Ann" },
                pages = new[] { new { id = "p1", title = "P", enabled = page, widgets = new[] { new { id = "w1", type = "jellyfin", x = 0, y = 0, w = 6, h = 4, options = options ?? new { } } } },
                    new { id = "p2", title = "Other", enabled = true, widgets = new[] { new { id = "w2", type = "clock", x = 0, y = 0, w = 6, h = 4, options = (object)new { } } } } },
            }));
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(Interlocked.Increment(ref _writes)));
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            lock (Calls) Calls.Add((r.Method, r.RequestUri!, r.Headers.TryGetValues("Authorization", out var a) ? a.Single() : null));
            if (Override is not null && await Override(r, ct) is { } custom) return custom;
            var path = r.RequestUri!.AbsolutePath;
            if (path.EndsWith("/Images/Primary")) return Picture("image/jpeg");
            return path switch
            {
                "/media/Sessions" => Json(Sessions),
                "/media/Shows/NextUp" => Json(NextUp),
                "/media/Users" => Json(JsonSerializer.Serialize(new object[] { new { Id = User, Name = "Ann", Policy = new { IsAdministrator = true } }, new { Id = "nope", Name = "Broken" }, new { Id = Id(2), Name = "Bob" } })),
                _ when path == $"/media/Users/{User}/Items/Resume" => Json(Resume),
                _ when path == $"/media/Users/{User}/Items" => Json(Latest),
                _ => new(HttpStatusCode.NotFound),
            };
        }

        public int Count(string end) { lock (Calls) return Calls.Count(c => c.Uri.AbsolutePath.EndsWith(end)); }
        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing && Directory.Exists(_dir)) Directory.Delete(_dir, true);
        }
    }

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    private static HttpResponseMessage Picture(string type) => new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new(type) } } };
    private static string Items(params object[] items) => JsonSerializer.Serialize(new { Items = items, TotalRecordCount = items.Length });
    private static object Movie(int id, string name, double? played = null) => new
    {
        Id = Id(id), Name = name, Type = "Movie", ProductionYear = 2024, RunTimeTicks = 72_000_000_000, Path = "/srv/films/secret.mkv",
        ImageTags = new { Primary = "a" + id }, UserData = new { PlayedPercentage = played },
    };
    private static object Episode(int id, int series, int number, double? played = null, string location = "FileSystem") => new
    {
        Id = Id(id), Name = "Part " + number, Type = "Episode", SeriesName = "Show " + series, SeriesId = Id(series), SeriesPrimaryImageTag = "b" + series,
        ParentIndexNumber = 2, IndexNumber = number, LocationType = location, ImageTags = new { Primary = "still" }, UserData = new { PlayedPercentage = played },
    };

    private static string Playing(object item, long position, bool paused = false) => JsonSerializer.Serialize(new object[]
    {
        new { Id = "session-secret", UserId = User, UserName = "Ann", DeviceName = "Living room", DeviceId = "device-secret", RemoteEndPoint = "203.0.113.9", PlayState = new { PositionTicks = position, IsPaused = paused }, NowPlayingItem = item },
        new { Id = "idle", UserName = "Bob", DeviceName = "Phone", PlayState = new { IsPaused = false } },
    });

    [Fact]
    public async Task PlayingHasTitleUserDeviceAndProgressAndNothingElseOfTheSession()
    {
        using var f = new Fixture();
        f.Sessions = Playing(Movie(1, "A film"), 18_000_000_000, paused: true);
        var s = await f.Monitor.Snapshot(default);
        Assert.Equal("ok", s.State);
        var p = Assert.Single(s.Playing);
        Assert.Equal(("A film", "Ann", "Living room", true), (p.Item.Title, p.User, p.Device, p.Paused));
        Assert.Equal((1800L, 7200L, 25.0), (p.Position!.Value, p.Duration!.Value, p.Item.Progress!.Value));
        var sent = JsonSerializer.Serialize(s);
        foreach (var secret in new[] { "session-secret", "device-secret", "203.0.113.9", "/srv/films", User, Key, "example.test" }) Assert.DoesNotContain(secret, sent);
    }

    [Fact]
    public async Task ALiveChannelHasNoDurationAndNoProgress()
    {
        using var f = new Fixture();
        f.Sessions = Playing(new { Id = Id(5), Name = "Channel 5", Type = "TvChannel" }, 50_000_000);
        var p = Assert.Single((await f.Monitor.Snapshot(default)).Playing);
        Assert.Null(p.Duration);
        Assert.Null(p.Item.Progress);
        Assert.Null(p.Item.Poster);
    }

    [Fact]
    public async Task ContinueWatchingIsWhatWasStartedThenNextUpWithoutDuplicates()
    {
        using var f = new Fixture();
        f.Resume = Items(Episode(11, 100, 3, 40), Movie(1, "A film", 12.5));
        // the started episode again, the next one of the same series, and another series
        f.NextUp = Items(Episode(11, 100, 3, 40), Episode(12, 100, 4), Episode(21, 200, 1));
        var resume = (await f.Monitor.Snapshot(default)).Resume;
        Assert.Equal([Id(11), Id(1), Id(21)], resume.Select(i => i.Id));
        Assert.Equal(("Show 100", "Part 3", 2, 3, 40.0), (resume[0].Title, resume[0].Name, resume[0].Season, resume[0].Episode, resume[0].Progress));
        Assert.Equal((Id(100), "b100"), (resume[0].Poster, resume[0].Tag)); // the series' poster, not the episode's still
        Assert.Equal((2024, Id(1)), (resume[1].Year, resume[1].Poster));
        Assert.Null(resume[2].Progress);
    }

    [Fact]
    public async Task LatestShowsASeriesOnceAndSkipsEpisodesWithoutAFile()
    {
        using var f = new Fixture();
        f.Latest = Items(Episode(13, 100, 5, location: "Virtual"), Episode(12, 100, 4), Episode(11, 100, 3), Movie(1, "A film", 50), Episode(21, 200, 1));
        var latest = (await f.Monitor.Snapshot(default)).Latest;
        Assert.Equal([Id(12), Id(1), Id(21)], latest.Select(i => i.Id));
        Assert.Null(latest[1].Progress);
    }

    [Theory]
    [InlineData(100, 2)] // the first page is full of one series: more is read, once
    [InlineData(99, 1)]  // the server has no more than that
    public async Task ALongSeriesAddedAtOnceDoesNotHideWhatWasAddedBefore(int episodes, int reads)
    {
        using var f = new Fixture();
        f.Latest = Items(Enumerable.Range(1, episodes).Select(n => Episode(1000 + n, 100, n)).ToArray());
        f.Override = (r, _) => Task.FromResult(r.RequestUri!.Query.Contains("StartIndex=100&") ? Json(Items(Episode(999, 100, 0), Movie(1, "A film"))) : null);
        var latest = (await f.Monitor.Snapshot(default)).Latest;
        Assert.Equal(reads, f.Count($"/Users/{User}/Items"));
        Assert.Equal(reads == 2 ? [Id(1001), Id(1)] : [Id(1001)], latest.Select(i => i.Id));
    }

    [Fact]
    public async Task ItOnlySendsGetRequestsWithTheKeyInTheHeader()
    {
        using var f = new Fixture();
        f.Latest = Items(Movie(1, "A film"));
        await f.Monitor.Snapshot(default);
        Assert.NotNull(await f.Monitor.Poster(Id(1), default));
        Assert.Equal(5, f.Calls.Count);
        Assert.All(f.Calls, c =>
        {
            Assert.Equal(HttpMethod.Get, c.Method);
            Assert.Equal($"MediaBrowser Token=\"{Key}\"", c.Auth);
            Assert.DoesNotContain(Key, c.Uri.ToString());
            Assert.StartsWith(Url + "/", c.Uri.ToString());
        });
        Assert.DoesNotContain("example.test", f.Log.Text.ToString());
        Assert.DoesNotContain(Key, f.Log.Text.ToString());
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task NothingIsAskedWhenOffOrWhenNoEnabledPageShowsTheWidget(bool enabled, bool page)
    {
        using var f = new Fixture(enabled: enabled, page: page);
        Assert.Equal("off", (await f.Monitor.Snapshot(default)).State);
        Assert.Null(await f.Monitor.Poster(Id(1), default));
        Assert.Empty(f.Calls);
    }

    [Fact]
    public async Task ASectionNoWidgetShowsIsNotAsked()
    {
        using var f = new Fixture(new { playing = false, resume = false });
        await f.Monitor.Snapshot(default);
        Assert.Equal($"/media/Users/{User}/Items", Assert.Single(f.Calls).Uri.AbsolutePath);
    }

    [Fact]
    public async Task AnAnswerIsSharedAndTheListsAreKeptLongerThanWhatIsPlaying()
    {
        using var f = new Fixture();
        await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => f.Monitor.Snapshot(default)));
        Assert.Equal((1, 1), (f.Count("/Sessions"), f.Count("/NextUp")));
        f.Clock += JellyfinMonitor.PlayingMs;
        await f.Monitor.Snapshot(default);
        Assert.Equal((2, 1), (f.Count("/Sessions"), f.Count("/NextUp")));
        f.Clock += JellyfinMonitor.ListsMs;
        await f.Monitor.Snapshot(default);
        Assert.Equal((3, 2), (f.Count("/Sessions"), f.Count("/NextUp")));
    }

    [Fact]
    public async Task ASettingsChangeWhileReadingDropsTheOldAnswer()
    {
        using var f = new Fixture();
        f.Sessions = Playing(Movie(1, "Old server"), 0);
        f.Override = (r, _) =>
        {
            if (r.RequestUri!.Host == "jellyfin.example.test") f.Write(url: "https://other.example.test/media", userId: User);
            return Task.FromResult<HttpResponseMessage?>(r.RequestUri.Host == "other.example.test" && r.RequestUri.AbsolutePath.EndsWith("/Sessions") ? Json(Playing(Movie(2, "New server"), 0)) : null);
        };
        Assert.Equal("New server", Assert.Single((await f.Monitor.Snapshot(default)).Playing).Item.Title);
    }

    [Fact]
    public async Task WithoutAUserOrWithAnUnknownOneWhatIsPlayingStillShows()
    {
        using var none = new Fixture(userId: "");
        none.Write(userId: "");
        none.Sessions = Playing(Movie(1, "A film"), 0);
        var s = await none.Monitor.Snapshot(default);
        Assert.Equal(("ok", "none", 1), (s.State, s.UserError, s.Playing.Count));

        using var unknown = new Fixture(userId: Id(999));
        unknown.Sessions = Playing(Movie(1, "A film"), 0);
        s = await unknown.Monitor.Snapshot(default);
        Assert.Equal(("ok", "unknown", 1), (s.State, s.UserError, s.Playing.Count));
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "", "auth")]
    [InlineData(HttpStatusCode.Forbidden, "", "auth")]
    [InlineData(HttpStatusCode.Found, "", "redirect")]
    [InlineData(HttpStatusCode.BadGateway, "", "server")]
    [InlineData(HttpStatusCode.OK, "<html>", "notJellyfin")]
    [InlineData(HttpStatusCode.OK, "{}", "notJellyfin")]
    public async Task AFailureIsAKindAndLeavesNoOldRows(HttpStatusCode code, string body, string kind)
    {
        using var f = new Fixture();
        f.Latest = Items(Movie(1, "A film"));
        Assert.Single((await f.Monitor.Snapshot(default)).Latest);
        f.Clock += JellyfinMonitor.PlayingMs;
        f.Override = (_, _) => Task.FromResult<HttpResponseMessage?>(new(code) { Content = new StringContent(body) });
        var s = await f.Monitor.Snapshot(default);
        Assert.Equal(("error", kind, 0), (s.State, s.ErrorKind, s.Latest.Count));
    }

    [Fact]
    public async Task AServerThatStallsIsATimeoutButAPhoneThatLeavesIsNot()
    {
        using var f = new Fixture(limit: TimeSpan.FromMilliseconds(100));
        f.Override = async (_, ct) => { await Task.Delay(Timeout.Infinite, ct); return null; };
        Assert.Equal("timeout", (await f.Monitor.Snapshot(default)).ErrorKind);
        f.Clock += JellyfinMonitor.PlayingMs;
        using var gone = new CancellationTokenSource();
        var read = f.Monitor.Snapshot(gone.Token);
        gone.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read);
    }

    [Fact]
    public async Task OnlyAPosterIdFromTheLastAnswerIsFetchedAndOnlyOnce()
    {
        using var f = new Fixture();
        f.Latest = Items(Movie(1, "A film"));
        Assert.Null(await f.Monitor.Poster(Id(1), default)); // nothing was read yet
        await f.Monitor.Snapshot(default);
        f.Calls.Clear();
        foreach (var id in new[] { null, "", Id(2), "../Users", Id(1) + "/../x", "https://evil.example/x.jpg" }) Assert.Null(await f.Monitor.Poster(id, default));
        Assert.Empty(f.Calls);
        Assert.Equal("image/jpeg", (await f.Monitor.Poster(Id(1), default))!.Value.Type);
        await f.Monitor.Poster(Id(1), default);
        Assert.Equal($"/media/Items/{Id(1)}/Images/Primary", Assert.Single(f.Calls).Uri.AbsolutePath);
    }

    [Fact]
    public async Task APosterInMemoryDoesNotWaitForTheOnesBeingFetched()
    {
        using var f = new Fixture();
        f.Latest = Items(Movie(1, "A"), Movie(2, "B"), Movie(3, "C"), Movie(4, "D"));
        await f.Monitor.Snapshot(default);
        await f.Monitor.Poster(Id(1), default);
        var hold = new TaskCompletionSource<HttpResponseMessage?>();
        f.Override = (_, _) => hold.Task;
        var slow = new[] { 2, 3, 4 }.Select(n => f.Monitor.Poster(Id(n), default)).ToArray(); // as many as are fetched at a time
        try { Assert.NotNull(await f.Monitor.Poster(Id(1), default).WaitAsync(TimeSpan.FromSeconds(5))); }
        finally
        {
            hold.SetResult(null);
            await Task.WhenAll(slow);
        }
    }

    [Fact]
    public async Task APosterUnderWayWhenJellyfinIsTurnedOffIsNeitherFetchedNorKept()
    {
        using var f = new Fixture();
        f.Latest = Items(Movie(1, "A"), Movie(2, "B"), Movie(3, "C"), Movie(4, "D"));
        await f.Monitor.Snapshot(default);
        var hold = new TaskCompletionSource<HttpResponseMessage?>();
        f.Override = (_, _) => hold.Task;
        var posters = new[] { 1, 2, 3, 4 }.Select(n => f.Monitor.Poster(Id(n), default)).ToArray(); // three are fetched, the fourth waits
        f.Write(userId: User, enabled: false);
        Assert.Equal("off", (await f.Monitor.Snapshot(default)).State);
        hold.SetResult(null);
        Assert.All(await Task.WhenAll(posters), p => Assert.Null(p));
        Assert.Equal(3, f.Count("/Images/Primary"));
        f.Override = null;
        f.Write(userId: User);
        await f.Monitor.Snapshot(default);
        Assert.NotNull(await f.Monitor.Poster(Id(1), default)); // fetched again, not from memory
        Assert.Equal(4, f.Count("/Images/Primary"));
    }

    [Theory]
    [InlineData("text/html")]
    [InlineData("image/svg+xml")]
    public async Task APosterThatIsNotAPictureIsRefused(string type)
    {
        using var f = new Fixture();
        f.Latest = Items(Movie(1, "A film"));
        await f.Monitor.Snapshot(default);
        f.Override = (_, _) => Task.FromResult<HttpResponseMessage?>(Picture(type));
        Assert.Null(await f.Monitor.Poster(Id(1), default));
    }

    [Fact]
    public async Task TheTestListsTheUsersWithTheStoredKeyOnlyForTheSameAddress()
    {
        using var f = new Fixture(page: false); // before a widget is on a page
        var r = await f.Monitor.Test(new() { Url = Url + "/" }, default);
        Assert.True(r.Ok);
        Assert.Equal([new JellyfinUser(User, "Ann"), new JellyfinUser(Id(2), "Bob")], r.Users);
        f.Calls.Clear();
        Assert.Equal("noKey", (await f.Monitor.Test(new() { Url = "https://other.example.test" }, default)).ErrorKind);
        Assert.Equal("noKey", (await f.Monitor.Test(new() { Url = Url, ApiKey = "" }, default)).ErrorKind);
        Assert.Equal("config", (await f.Monitor.Test(new() { Url = "http://203.0.113.5", ApiKey = Key }, default)).ErrorKind);
        Assert.Empty(f.Calls);
    }

    [Theory]
    [InlineData("https://jellyfin.example.test", true)]
    [InlineData("https://203.0.113.5:8920/base/", true)]
    [InlineData("http://192.168.1.10:8096", true)]
    [InlineData("http://127.0.0.1:8096", true)]
    [InlineData("http://[fd00::1]:8096", true)]
    [InlineData("http://media.home:8096", true)] // checked when it connects
    [InlineData("http://203.0.113.5:8096", false)]
    [InlineData("http://[2001:db8::1]:8096", false)]
    [InlineData("192.168.1.10:8096", false)]
    [InlineData("ftp://192.168.1.10", false)]
    [InlineData("https://ann:pass@jellyfin.example.test", false)]
    [InlineData("https://jellyfin.example.test/?x=1", false)]
    public void OnlyHttpsOrALocalHttpAddressIsUsedAndASaveSaysSo(string url, bool ok)
    {
        Assert.Equal(ok, JellyfinConfig.ParseServer(url) is not null);
        Assert.Equal(ok, JellyfinConfig.Invalid(new() { Url = url }, new()) is null);
        Assert.Equal(url, JellyfinConfig.Normalized(new() { Url = url }).Url); // never dropped
    }

    [Fact]
    public void AKeyThatCannotBeSentIsRefusedOnSave()
    {
        Assert.NotNull(JellyfinConfig.Invalid(new() { ApiKey = "abc\" x=\"1" }, new()));
        Assert.Null(JellyfinConfig.Invalid(new() { ApiKey = " " + Key + " " }, new()));
        Assert.Null(JellyfinConfig.Invalid(new(), new()));
        Assert.Null(JellyfinConfig.Invalid(null, new()));
    }

    [Fact]
    public void AStoredMistakeDoesNotBlockOtherSettingsUntilJellyfinIsTurnedOn()
    {
        foreach (var bad in new Func<bool, JellyfinConfig>[] { on => new() { Enabled = on, Url = "nowhere" }, on => new() { Enabled = on, Url = Url, ApiKey = "a-b" } })
        {
            Assert.Null(JellyfinConfig.Invalid(bad(false), bad(false)));
            Assert.Null(JellyfinConfig.Invalid(bad(true), bad(true)));
            Assert.Null(JellyfinConfig.Invalid(bad(false), bad(true)));
            Assert.NotNull(JellyfinConfig.Invalid(bad(true), bad(false)));
        }
        Assert.NotNull(JellyfinConfig.Invalid(new() { Url = "elsewhere" }, new() { Url = "nowhere" }));
    }

    [Fact]
    public async Task AnHttpNameOutsideTheLocalNetworkIsRefusedBeforeAnythingIsSent()
    {
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        var port = ((IPEndPoint)server.LocalEndpoint).Port;
        using var f = new Fixture(url: $"http://media.example.test:{port}");
        using var m = new JellyfinMonitor(f.Config, f.Log, JellyfinMonitor.NewHandler((_, _) => Task.FromResult(new[] { IPAddress.Parse("203.0.113.5") })));
        Assert.Equal("notLocal", (await m.Snapshot(default)).ErrorKind);
        Assert.False(server.Pending());
    }

    [Fact]
    public void TheKeyIsWriteOnlyAndStaysWithItsAddress()
    {
        var settings = new JsonObject { ["jellyfin"] = new JsonObject { ["url"] = Url, ["apiKey"] = Key } };
        JellyfinConfig.Redact(settings);
        Assert.DoesNotContain(Key, settings.ToJsonString());
        Assert.True((bool)settings["jellyfin"]!["apiKeySet"]!);

        var stored = new AgentConfig { Jellyfin = new() { Url = Url, ApiKey = Key } };
        string? Saved(JellyfinConfig sent)
        {
            var proposed = new AgentConfig { Jellyfin = sent };
            ConfigStore.KeepWriteOnly(proposed, stored);
            return proposed.Jellyfin.ApiKey;
        }
        Assert.Equal(Key, Saved(new() { Url = Url + "/" }));
        Assert.Equal("", Saved(new() { Url = Url, ApiKey = "" }));
        Assert.Equal("new", Saved(new() { Url = Url, ApiKey = "new" }));
        Assert.Null(Saved(new() { Url = "https://other.example.test" }));
    }

    [Fact]
    public void ThePhoneGetsNoneOfTheSettingsAndOnlyTheTwoReadPaths()
    {
        using var f = new Fixture();
        var sent = JsonSerializer.Serialize(f.Config.Get().ToPublic());
        foreach (var secret in new[] { Key, "example.test", User, "Ann" }) Assert.DoesNotContain(secret, sent);
        Assert.True(Lan.AllowedOverLan(new PathString("/api/jellyfin")));
        Assert.True(Lan.AllowedOverLan(new PathString("/api/jellyfin/poster")));
        Assert.False(Lan.AllowedOverLan(new PathString("/api/jellyfin/test")));
        Assert.False(new AgentConfig().Jellyfin.Enabled);
    }
}
