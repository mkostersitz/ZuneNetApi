using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Zune.DB;
using Zune.Net.Federation.OneDrive;
using Zune.Net.Federation.Providers;
using Xunit;

namespace Zune.Net.Federation.Tests;

/// <summary>A stand-in for the providers' token and API endpoints.</summary>
public class FakeProviders : HttpMessageHandler
{
    public int TokenCalls;
    public int RefreshCalls;
    public int RevokeCalls;
    public string? LastTokenAuthorization;
    public string? LastTokenBody;
    public bool RejectRefresh;
    public bool NoSpecialMusic;
    /// <summary>The music folder's delta pages: the first scan, then the next one.</summary>
    public int MusicDeltaCalls;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        string url = request.RequestUri!.AbsoluteUri;
        if (url == "https://accounts.spotify.com/api/token")
        {
            LastTokenAuthorization = request.Headers.Authorization?.ToString();
            LastTokenBody = await request.Content!.ReadAsStringAsync(ct);
            var form = QueryHelpers.ParseQuery(LastTokenBody);
            if (form["grant_type"] == "refresh_token")
            {
                RefreshCalls++;
                return RejectRefresh
                    ? Json(new { error = "invalid_grant", error_description = "Refresh token revoked" }, HttpStatusCode.BadRequest)
                    : Json(new { access_token = "spotify-access-2", expires_in = 3600, token_type = "Bearer" });
            }
            TokenCalls++;
            return form["code"] == "good-code"
                ? Json(new { access_token = "spotify-access-1", refresh_token = "spotify-refresh-1", expires_in = 3600, scope = "user-library-read" })
                : Json(new { error = "invalid_grant", error_description = "Bad code" }, HttpStatusCode.BadRequest);
        }
        if (url == "https://api.spotify.com/v1/me")
            return Json(new { id = "mike_spotify", display_name = "Mike S" });
        if (url.StartsWith("https://api.spotify.com/v1/me/tracks"))
            return request.Headers.Authorization?.Parameter is "spotify-access-1" or "spotify-access-2"
                ? Json(new { total = 42, items = Array.Empty<object>() })
                : new HttpResponseMessage(HttpStatusCode.Unauthorized);
        if (url == "https://login.microsoftonline.com/consumers/oauth2/v2.0/token")
            return Json(new { access_token = "ms-access-1", refresh_token = "ms-refresh-1", expires_in = 3600 });
        if (url == "https://graph.microsoft.com/v1.0/me")
            return Json(new { id = "ms-user", displayName = "Mike K", userPrincipalName = "music@example.com" });
        if (url.StartsWith("https://graph.microsoft.com/v1.0/me/drive/root:/My%20Music?"))
            return Json(new { name = "My Music", parentReference = new { path = "/drive/root:" }, folder = new { childCount = 871 },
                children = new[] { new { name = "Dire Straits" } } });
        if (url.StartsWith("https://graph.microsoft.com/v1.0/me/drive/root:/Music?"))
            return Json(new { name = "Music", parentReference = new { path = "/drive/root:" }, folder = new { childCount = 3 },
                children = new[] { new { name = "AC DC" }, new { name = "Accept" } } });
        if (url.StartsWith("https://graph.microsoft.com/v1.0/me/drive/special/music?") && !NoSpecialMusic)
            return Json(new { id = "music-1", name = "Music 1", parentReference = new { path = "/drive/root:" }, folder = new { childCount = 2 } });
        if (url.StartsWith("https://graph.microsoft.com/v1.0/me/drive/items/music-1/delta"))
            return Json(MusicDelta(url));
        if (url.StartsWith("https://graph.microsoft.com/v1.0/me/drive/items/") && url.Contains("downloadUrl"))
        {
            string id = request.RequestUri.Segments[^1];
            return Json(new Dictionary<string, object> { ["id"] = id, ["@microsoft.graph.downloadUrl"] = $"https://download.test/{id}" });
        }
        if (url == "https://download.test/locked")
            // An ASF header with a Content Encryption Object: Windows Media DRM.
            return new HttpResponseMessage(HttpStatusCode.PartialContent)
            { Content = new ByteArrayContent([.. new byte[16], .. Guid.Parse("2211b3fb-bd23-11d2-b4b7-00a0c955fc6e").ToByteArray()]) };
        if (url == "https://download.test/plain")
            // Tagged with Picard: no MusicBrainz search needed.
            return new HttpResponseMessage(HttpStatusCode.PartialContent)
            { Content = new ByteArrayContent(TagBytes.Asf(("MusicBrainz/Track Id", TagBytes.Recording.ToString()))) };
        if (url == "https://oauth2.googleapis.com/revoke")
        {
            RevokeCalls++;
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
        return new HttpResponseMessage(HttpStatusCode.NotFound);
    }

    object MusicDelta(string url)
    {
        MusicDeltaCalls++;
        if (url.Contains("token=next"))
            // The second scan: one song deleted, nothing else changed.
            return new Dictionary<string, object>
            {
                ["value"] = new object[] { new { id = "song-2", deleted = new { state = "deleted" } } },
                ["@odata.deltaLink"] = "https://graph.microsoft.com/v1.0/me/drive/items/music-1/delta?token=next",
            };
        return new Dictionary<string, object>
        {
            ["value"] = new object[]
            {
                new { id = "music-1", name = "Music 1", folder = new { childCount = 1 } },
                new { id = "artist-1", name = "Dire Straits", folder = new { childCount = 1 }, parentReference = new { id = "music-1" } },
                new { id = "album-1", name = "Brothers in Arms", folder = new { childCount = 3 }, parentReference = new { id = "artist-1" } },
                new
                {
                    id = "song-1", name = "02 Money for Nothing.mp3", size = 8_000_000, parentReference = new { id = "album-1" },
                    file = new { mimeType = "audio/mpeg" },
                    audio = new { artist = "Dire Straits", album = "Brothers in Arms", title = "Money for Nothing", track = 2, duration = 506000 },
                },
                // No tags: artist and album come from the folders, the title from the file name.
                new { id = "song-2", name = "03 - Walk of Life.mp3", size = 5_000_000, parentReference = new { id = "album-1" }, file = new { mimeType = "audio/mpeg" } },
                new { id = "locked", name = "Your Latest Trick.wma", size = 6_000_000, parentReference = new { id = "album-1" }, file = new { mimeType = "audio/x-ms-wma" } },
                new { id = "plain", name = "Why Worry.wma", size = 6_000_000, parentReference = new { id = "album-1" }, file = new { mimeType = "audio/x-ms-wma" } },
                new { id = "cover", name = "folder.jpg", size = 1000, parentReference = new { id = "album-1" }, file = new { mimeType = "image/jpeg" } },
            },
            ["@odata.deltaLink"] = "https://graph.microsoft.com/v1.0/me/drive/items/music-1/delta?token=next",
        };
    }

    static HttpResponseMessage Json(object body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
}

/// <summary>Identifies "Money for Nothing" only, without calling MusicBrainz.</summary>
public class FakeMatcher() : MusicBrainzMatcher(Microsoft.Extensions.Logging.Abstractions.NullLogger<MusicBrainzMatcher>.Instance)
{
    public static readonly Guid MoneyForNothing = Guid.Parse("5e8c2a5a-6d0c-4b2f-9c39-c1a3d5c3a001");

    /// <summary>Answer like a rate-limited MusicBrainz.</summary>
    public bool Busy;

    public override Task MatchAsync(Zune.DB.Models.OneDriveItem song, CancellationToken ct)
    {
        if (Busy)
            throw new MusicBrainzBusyException(new HttpRequestException("MusicBrainz still busy after 3 retries"));
        song.MatchedAt = DateTime.UtcNow;
        if (song.Title == "Money for Nothing")
        {
            song.MatchState = Zune.DB.Models.OneDriveMatch.Matched;
            song.RecordingId = MoneyForNothing;
            song.ArtistName = "Dire Straits";
        }
        else
            song.MatchState = Zune.DB.Models.OneDriveMatch.NotFound;
        return Task.CompletedTask;
    }
}

public sealed class FederationFixture : IDisposable
{
    public const string AdminKey = "test-admin-key";
    public const string DataKey = "MDEyMzQ1Njc4OWFiY2RlZjAxMjM0NTY3ODlhYmNkZWY="; // 32 bytes

    readonly TestMongo _mongo;
    public FakeProviders Providers { get; } = new();
    public WebApplicationFactory<Program> Factory { get; }
    public IMongoDatabase Database { get; }
    public ZuneNetContext Db { get; }

    public FederationFixture()
    {
        _mongo = new TestMongo();

        Factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("ZuneNetContext:ConnectionString", _mongo.ConnectionString);
            b.UseSetting("ZuneNetContext:DatabaseName", "ZuneTest");
            b.UseSetting("ZuneNetContext:DataKey", DataKey);
            b.UseSetting("Federation:PublicBaseUrl", "https://accounts.test");
            b.UseSetting("Federation:KeysDirectory", "");
            b.UseSetting("Federation:AdminKey", AdminKey);
            b.UseSetting("Federation:OneDriveIndexing", "off");
            b.UseSetting("Federation:Providers:spotify:ClientId", "spotify-client");
            b.UseSetting("Federation:Providers:spotify:ClientSecret", "spotify-secret");
            b.UseSetting("Federation:Providers:onedrive:ClientId", "onedrive-client");
            b.UseSetting("Federation:Providers:onedrive:ClientSecret", "onedrive-secret");
            b.ConfigureTestServices(s =>
            {
                s.AddHttpClient<OAuthClient>().ConfigurePrimaryHttpMessageHandler(() => Providers);
                s.AddSingleton<MusicBrainzMatcher, FakeMatcher>();
            });
        });
        // Start the app before touching the Zune models: it registers the Guid serializer they need.
        _ = Factory.Server;
        Database = new MongoClient(_mongo.ConnectionString).GetDatabase("ZuneTest");
        Db = new ZuneNetContext(new ZuneNetContextSettings { ConnectionString = _mongo.ConnectionString, DatabaseName = "ZuneTest", DataKey = DataKey });
    }

    public void Dispose()
    {
        Factory.Dispose();
        _mongo.Dispose();
    }
}

public class LinkedAccountsTests(FederationFixture fx) : IClassFixture<FederationFixture>
{
    static readonly Regex CsrfField = new("name=\"__RequestVerificationToken\" value=\"([^\"]+)\"");

    async Task<HttpClient> SignedInClientAsync(string userName)
    {
        if (await fx.Db.GetLocalAccountAsync(userName) == null)
            await fx.Db.UpsertLocalAccountAsync(PasswordHasher.CreateAccount(userName, "zune-pass"));

        var client = fx.Factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            BaseAddress = new Uri("https://accounts.test"),
        });
        string page = await client.GetStringAsync("/signin");
        var response = await client.PostAsync("/signin", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = CsrfField.Match(page).Groups[1].Value,
            ["userName"] = userName.ToUpperInvariant(),
            ["password"] = "zune-pass",
        }));
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/", response.Headers.Location!.OriginalString);
        return client;
    }

    static async Task<string> CsrfAsync(HttpClient client) =>
        CsrfField.Match(await client.GetStringAsync("/")).Groups[1].Value;

    static Task<HttpResponseMessage> PostFormAsync(HttpClient client, string url, string csrf, params (string, string)[] fields)
    {
        var form = fields.Select(f => new KeyValuePair<string, string>(f.Item1, f.Item2)).ToList();
        form.Add(new("__RequestVerificationToken", csrf));
        return client.PostAsync(url, new FormUrlEncodedContent(form));
    }

    async Task<(HttpClient Client, string Csrf)> LinkSpotifyAsync(string userName)
    {
        var client = await SignedInClientAsync(userName);
        string csrf = await CsrfAsync(client);
        var start = await PostFormAsync(client, "/link/spotify/start", csrf);
        Assert.Equal(HttpStatusCode.Redirect, start.StatusCode);
        var authorize = start.Headers.Location!;
        var q = QueryHelpers.ParseQuery(authorize.Query);
        var callback = await client.GetAsync($"/link/spotify/callback?code=good-code&state={Uri.EscapeDataString(q["state"]!)}");
        Assert.Equal("/?notice=linked&service=spotify", callback.Headers.Location!.OriginalString);
        return (client, csrf);
    }

    [Fact]
    public async Task Pages_need_a_Zune_sign_in()
    {
        var client = fx.Factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var response = await client.GetAsync("/");
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.StartsWith("http://localhost/signin", response.Headers.Location!.ToString());
    }

    [Fact]
    public async Task Wrong_password_is_refused()
    {
        await fx.Db.UpsertLocalAccountAsync(PasswordHasher.CreateAccount("wrongpw", "right-pass"));
        var client = fx.Factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        string page = await client.GetStringAsync("/signin");
        var response = await PostFormAsync(client, "/signin", CsrfField.Match(page).Groups[1].Value,
            ("userName", "wrongpw"), ("password", "nope"));
        Assert.Equal("/signin?error=1", response.Headers.Location!.OriginalString);
    }

    [Fact]
    public async Task Zune_tag_works_as_the_sign_in_name()
    {
        await fx.Db.UpsertLocalAccountAsync(PasswordHasher.CreateAccount("tagger@example.com", "tag-pass"));
        await fx.Db.CreateAsync(new Zune.DB.Models.Member
        {
            Id = Zune.DB.Models.Member.GetGuidFromUserName("tagger@example.com"),
            UserName = "tagger@example.com",
            ZuneTag = "Tagger One",
        });
        var client = fx.Factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        string page = await client.GetStringAsync("/signin");
        var response = await PostFormAsync(client, "/signin", CsrfField.Match(page).Groups[1].Value,
            ("userName", "tagger one"), ("password", "tag-pass"));
        Assert.Equal("/", response.Headers.Location!.OriginalString);
    }

    [Fact]
    public async Task Start_sends_the_browser_to_the_provider_with_PKCE()
    {
        var client = await SignedInClientAsync("startuser");
        var response = await PostFormAsync(client, "/link/spotify/start", await CsrfAsync(client));
        var location = response.Headers.Location!;
        Assert.Equal("accounts.spotify.com", location.Host);
        var q = QueryHelpers.ParseQuery(location.Query);
        Assert.Equal("spotify-client", q["client_id"]);
        Assert.Equal("https://accounts.test/link/spotify/callback", q["redirect_uri"]);
        Assert.Equal("S256", q["code_challenge_method"]);
        Assert.False(string.IsNullOrEmpty(q["state"]));
        Assert.Contains("user-library-read", q["scope"].ToString());
        Assert.Equal("true", q["show_dialog"]);
    }

    [Fact]
    public void OneDrive_test_names_the_folder_it_found()
    {
        var json = JsonDocument.Parse("""
            {"name":"Old Music","parentReference":{"path":"/drive/root:/Archive"},"folder":{"childCount":2},
             "children":[{"name":"desktop.ini"},{"name":"Playlists"}]}
            """).RootElement;
        Assert.Equal("Music folder is /Archive/Old Music with 2 item(s): desktop.ini, Playlists.", ProviderCatalog.DescribeOneDriveMusic(json));

        var atRoot = JsonDocument.Parse("""{"name":"Music","parentReference":{"path":"/drive/root:"},"folder":{"childCount":0}}""").RootElement;
        Assert.Equal("Music folder is /Music with 0 item(s).", ProviderCatalog.DescribeOneDriveMusic(atRoot));
    }

    [Fact]
    public void Microsoft_and_Google_always_show_the_account_picker()
    {
        Assert.Equal("select_account", ProviderCatalog.FindOAuth("onedrive")!.ExtraAuthorizeParams["prompt"]);
        Assert.Contains("select_account", ProviderCatalog.FindOAuth("youtube")!.ExtraAuthorizeParams["prompt"]);
    }

    [Fact]
    public async Task Start_without_csrf_token_is_refused()
    {
        var client = await SignedInClientAsync("csrfuser");
        var response = await client.PostAsync("/link/spotify/start", new FormUrlEncodedContent([]));
        Assert.Equal("/?notice=bad-request", response.Headers.Location!.OriginalString);
    }

    [Fact]
    public async Task Linking_stores_encrypted_tokens_and_the_page_shows_them()
    {
        var (client, _) = await LinkSpotifyAsync("linkuser");

        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("spotify-client:spotify-secret")), fx.Providers.LastTokenAuthorization);
        Assert.Contains("code_verifier=", fx.Providers.LastTokenBody);

        var raw = await fx.Database.GetCollection<BsonDocument>("LinkedAccounts")
            .Find(new BsonDocument("_id", "linkuser|spotify")).FirstAsync();
        Assert.StartsWith(FieldProtector.Prefix, raw["AccessToken"].AsString);
        Assert.StartsWith(FieldProtector.Prefix, raw["RefreshToken"].AsString);
        Assert.Equal("mike_spotify", raw["ExternalUserId"].AsString);

        string page = await client.GetStringAsync("/?notice=linked&service=spotify");
        Assert.Contains("Spotify is linked.", page);
        Assert.Contains("as Mike S", page);
        Assert.DoesNotContain("spotify-access-1", page);
    }

    [Fact]
    public async Task A_state_from_another_account_is_refused()
    {
        var alice = await SignedInClientAsync("alice");
        var start = await PostFormAsync(alice, "/link/spotify/start", await CsrfAsync(alice));
        string state = QueryHelpers.ParseQuery(start.Headers.Location!.Query)["state"]!;

        var bob = await SignedInClientAsync("bob");
        var callback = await bob.GetAsync($"/link/spotify/callback?code=good-code&state={Uri.EscapeDataString(state)}");
        Assert.Equal("/?notice=failed&service=spotify&detail=invalid_state", callback.Headers.Location!.OriginalString);
    }

    [Fact]
    public async Task Provider_denial_comes_back_as_a_notice()
    {
        var client = await SignedInClientAsync("denyuser");
        var callback = await client.GetAsync("/link/spotify/callback?error=access_denied&state=x");
        Assert.Equal("/?notice=denied&service=spotify&detail=access_denied", callback.Headers.Location!.OriginalString);
        Assert.Contains("Spotify sign-in was cancelled (access_denied).", await client.GetStringAsync(callback.Headers.Location!.OriginalString));
    }

    [Fact]
    public async Task Test_reads_the_library_and_records_the_result()
    {
        var (client, csrf) = await LinkSpotifyAsync("testuser");
        var response = await PostFormAsync(client, "/link/spotify/test", csrf);
        Assert.Equal("/?notice=tested&service=spotify", response.Headers.Location!.OriginalString);
        Assert.Contains("OK: 42 saved song(s).", await client.GetStringAsync("/"));
    }

    [Fact]
    public async Task OneDrive_is_indexed_for_the_other_Zune_services()
    {
        var client = await SignedInClientAsync("indexuser");
        string csrf = await CsrfAsync(client);
        var start = await PostFormAsync(client, "/link/onedrive/start", csrf);
        string state = QueryHelpers.ParseQuery(start.Headers.Location!.Query)["state"]!;
        await client.GetAsync($"/link/onedrive/callback?code=x&state={Uri.EscapeDataString(state)}");
        // Linking queues a scan.
        Assert.True(fx.Factory.Services.GetRequiredService<OneDriveIndexService>().IsQueued("indexuser"));

        async Task<OneDriveIndexer.ScanResult> ScanAsync()
        {
            using var scope = fx.Factory.Services.CreateScope();
            return await scope.ServiceProvider.GetRequiredService<OneDriveIndexer>().ScanAsync("indexuser");
        }

        int deltaCalls = fx.Providers.MusicDeltaCalls;
        // MusicBrainz is rate limiting: songs are indexed, and lookups wait for the next scan.
        var matcher = (FakeMatcher)fx.Factory.Services.GetRequiredService<MusicBrainzMatcher>();
        MusicBrainzMatcher.BusyPause = TimeSpan.Zero;
        matcher.Busy = true;
        var first = await ScanAsync();
        matcher.Busy = false;
        Assert.Null(first.Error);
        Assert.Equal(4, first.Songs);
        Assert.Equal(0, first.Photos);
        // Only the song whose tags carry a MusicBrainz id.
        Assert.Equal(1, first.Matched);

        var store = fx.Factory.Services.GetRequiredService<OneDriveStore>();
        var walk = await store.GetItemAsync("indexuser", "song-2");
        Assert.Equal(("Dire Straits", "Brothers in Arms", "Walk of Life"), (walk!.Artist, walk.Album, walk.Title));
        Assert.True((await store.GetItemAsync("indexuser", "locked"))!.Protected);
        Assert.False((await store.GetItemAsync("indexuser", "plain"))!.Protected);
        Assert.Null(await store.GetItemAsync("indexuser", "cover"));

        Assert.Null((await store.GetItemAsync("indexuser", "song-1"))!.MatchState);
        var plain = (await store.GetItemAsync("indexuser", "plain"))!;
        Assert.Equal((Zune.DB.Models.OneDriveMatch.Matched, TagBytes.Recording), (plain.MatchState, plain.RecordingId!.Value));

        // What catalog and commerce look up: by artist and title, and by MusicBrainz recording.
        Guid memberId = walk.MemberId;
        Assert.NotNull(await fx.Db.FindOneDriveSongAsync(memberId, "Dire Straits", "Walk of Life (Remastered)", null, TimeSpan.Zero));
        Assert.Null(await fx.Db.FindOneDriveSongAsync(memberId, "Dire Straits", "Your Latest Trick", null, TimeSpan.Zero));

        // The next scan reads only what changed since the last one (song-2 deleted) and
        // looks up the songs MusicBrainz was too busy for.
        var second = await ScanAsync();
        Assert.Equal(3, second.Songs);
        Assert.Equal(2, second.Matched);
        Assert.Equal(deltaCalls + 2, fx.Providers.MusicDeltaCalls);
        Assert.Null(await store.GetItemAsync("indexuser", "song-2"));
        Assert.Equal("song-1", (await fx.Db.GetOneDriveSongByRecordingAsync(memberId, FakeMatcher.MoneyForNothing))!.ItemId);
        Assert.Equal(2, (await fx.Db.ListMatchedOneDriveSongsAsync(memberId)).Count);

        var api = fx.Factory.CreateClient();
        Assert.Equal(HttpStatusCode.Forbidden, (await api.GetAsync("/api/users/indexuser/onedrive/items/song-1/download")).StatusCode);
        api.DefaultRequestHeaders.Add("X-Zune-Admin-Key", FederationFixture.AdminKey);
        var download = await api.GetFromJsonAsync<JsonElement>("/api/users/indexuser/onedrive/items/song-1/download");
        Assert.Equal("https://download.test/song-1", download.GetProperty("url").GetString());
        // DRM-protected songs aren't offered.
        Assert.Equal(HttpStatusCode.NotFound, (await api.GetAsync("/api/users/indexuser/onedrive/items/locked/download")).StatusCode);

        Assert.Contains("Indexed: 3 song(s), 2 identified on MusicBrainz, 1 DRM-protected (skipped); 0 picture(s); 0 video(s).",
            await client.GetStringAsync("/"));

        // Unlinking forgets the index.
        await PostFormAsync(client, "/link/onedrive/unlink", csrf);
        Assert.Equal(0, await store.CountAsync("indexuser", Zune.DB.Models.OneDriveKind.Music));
        Assert.Null(await fx.Db.FindOneDriveSongAsync(memberId, "Dire Straits", "Money for Nothing", null, TimeSpan.Zero));
    }

    [Fact]
    public async Task OneDrive_test_uses_the_chosen_music_folder()
    {
        var client = await SignedInClientAsync("driveuser");
        string csrf = await CsrfAsync(client);
        var start = await PostFormAsync(client, "/link/onedrive/start", csrf);
        Assert.Equal("select_account", QueryHelpers.ParseQuery(start.Headers.Location!.Query)["prompt"]);
        string state = QueryHelpers.ParseQuery(start.Headers.Location!.Query)["state"]!;
        await client.GetAsync($"/link/onedrive/callback?code=x&state={Uri.EscapeDataString(state)}");

        await PostFormAsync(client, "/link/onedrive/test", csrf);
        string linked = await client.GetStringAsync("/");
        Assert.Contains("Music folder is /Music 1 with 2 item(s).", linked);
        Assert.Contains("as music@example.com", linked);

        var bad = await PostFormAsync(client, "/link/onedrive/folder", csrf, ("folder", "../secret"));
        Assert.Equal("/?notice=bad-folder", bad.Headers.Location!.OriginalString);

        var saved = await PostFormAsync(client, "/link/onedrive/folder", csrf, ("folder", "/My Music/"));
        Assert.Equal("/?notice=folder", saved.Headers.Location!.OriginalString);
        await PostFormAsync(client, "/link/onedrive/test", csrf);
        string page = await client.GetStringAsync("/");
        Assert.Contains("Music folder is /My Music with 871 item(s): Dire Straits.", page);
        Assert.Contains("name=\"folder\" value=\"My Music\"", page);
    }

    [Fact]
    public async Task OneDrive_test_falls_back_to_a_top_level_Music_folder()
    {
        var client = await SignedInClientAsync("nospecialuser");
        string csrf = await CsrfAsync(client);
        var start = await PostFormAsync(client, "/link/onedrive/start", csrf);
        string state = QueryHelpers.ParseQuery(start.Headers.Location!.Query)["state"]!;
        await client.GetAsync($"/link/onedrive/callback?code=x&state={Uri.EscapeDataString(state)}");

        fx.Providers.NoSpecialMusic = true;
        try
        {
            await PostFormAsync(client, "/link/onedrive/test", csrf);
            Assert.Contains("No special Music folder on this drive, so using /Music. Music folder is /Music with 3 item(s): AC DC, Accept.",
                System.Net.WebUtility.HtmlDecode(await client.GetStringAsync("/")));

            await PostFormAsync(client, "/link/onedrive/folder", csrf, ("folder", "Nope"));
            await PostFormAsync(client, "/link/onedrive/test", csrf);
            Assert.Contains("the chosen Music folder wasn't found (HTTP 404)",
                System.Net.WebUtility.HtmlDecode(await client.GetStringAsync("/")));
        }
        finally { fx.Providers.NoSpecialMusic = false; }
    }

    [Fact]
    public async Task Token_api_needs_the_admin_key_and_refreshes_expiring_tokens()
    {
        await LinkSpotifyAsync("apiuser");
        var api = fx.Factory.CreateClient();

        Assert.Equal(HttpStatusCode.Forbidden, (await api.GetAsync("/api/users/apiuser/links/spotify/token")).StatusCode);

        api.DefaultRequestHeaders.Add("X-Zune-Admin-Key", FederationFixture.AdminKey);
        var fresh = await api.GetFromJsonAsync<JsonElement>("/api/users/apiuser/links/spotify/token");
        Assert.Equal("spotify-access-1", fresh.GetProperty("access_token").GetString());

        // Make the token about to expire: the API refreshes before answering.
        await fx.Database.GetCollection<BsonDocument>("LinkedAccounts").UpdateOneAsync(
            new BsonDocument("_id", "apiuser|spotify"),
            new BsonDocument("$set", new BsonDocument("ExpiresAt", DateTime.UtcNow.AddMinutes(1))));
        int before = fx.Providers.RefreshCalls;
        var refreshed = await api.GetFromJsonAsync<JsonElement>("/api/users/apiuser/links/spotify/token");
        Assert.Equal("spotify-access-2", refreshed.GetProperty("access_token").GetString());
        Assert.Equal(before + 1, fx.Providers.RefreshCalls);
    }

    [Fact]
    public async Task A_rejected_refresh_marks_the_link_for_relinking()
    {
        var (client, _) = await LinkSpotifyAsync("relinkuser");
        await fx.Database.GetCollection<BsonDocument>("LinkedAccounts").UpdateOneAsync(
            new BsonDocument("_id", "relinkuser|spotify"),
            new BsonDocument("$set", new BsonDocument("ExpiresAt", DateTime.UtcNow.AddMinutes(-5))));
        fx.Providers.RejectRefresh = true;
        try
        {
            var api = fx.Factory.CreateClient();
            api.DefaultRequestHeaders.Add("X-Zune-Admin-Key", FederationFixture.AdminKey);
            Assert.Equal(HttpStatusCode.NotFound, (await api.GetAsync("/api/users/relinkuser/links/spotify/token")).StatusCode);
            Assert.Contains("Link again", await client.GetStringAsync("/"));
        }
        finally
        {
            fx.Providers.RejectRefresh = false;
        }
    }

    [Fact]
    public async Task Unlink_deletes_the_tokens()
    {
        var (client, csrf) = await LinkSpotifyAsync("unlinkuser");
        var response = await PostFormAsync(client, "/link/spotify/unlink", csrf);
        // Spotify has no revoke endpoint, so it is only deleted here.
        Assert.Equal("/?notice=unlinked&service=spotify", response.Headers.Location!.OriginalString);
        Assert.Equal(0, await fx.Database.GetCollection<BsonDocument>("LinkedAccounts")
            .CountDocumentsAsync(new BsonDocument("_id", "unlinkuser|spotify")));
    }

    [Fact]
    public async Task Subscriptions_keep_only_known_services()
    {
        var client = await SignedInClientAsync("subuser");
        await PostFormAsync(client, "/subscriptions", await CsrfAsync(client),
            ("service", "primevideo"), ("service", "disneyplus"), ("service", "bogus"));
        var api = fx.Factory.CreateClient();
        api.DefaultRequestHeaders.Add("X-Zune-Admin-Key", FederationFixture.AdminKey);
        var subs = await api.GetFromJsonAsync<string[]>("/api/users/subuser/subscriptions");
        Assert.Equal(new[] { "primevideo", "disneyplus" }, subs);
        Assert.Contains("value=\"primevideo\" checked", await client.GetStringAsync("/"));
    }

    [Fact]
    public async Task Pending_purchase_round_trip()
    {
        var client = await SignedInClientAsync("buyuser");
        var api = fx.Factory.CreateClient();
        api.DefaultRequestHeaders.Add("X-Zune-Admin-Key", FederationFixture.AdminKey);

        var bad = await api.PostAsJsonAsync("/api/users/buyuser/purchases",
            new { service = "primevideo", title = "X", storeUrl = "javascript:alert(1)" });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);

        var created = await api.PostAsJsonAsync("/api/users/BuyUser/purchases",
            new { service = "primevideo", title = "The Movie", storeUrl = "https://www.amazon.com/dp/B000TEST", offer = "rent", priceText = "$3.99", source = "zune-client" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Guid id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        string page = await client.GetStringAsync("/");
        Assert.Contains("The Movie", page);
        Assert.Contains("href=\"https://www.amazon.com/dp/B000TEST\"", page);

        // Someone else can't resolve it.
        var other = await SignedInClientAsync("otherbuyer");
        await PostFormAsync(other, $"/purchases/{id}/bought", await CsrfAsync(other));
        Assert.Contains("I bought it", await client.GetStringAsync("/"));

        var done = await PostFormAsync(client, $"/purchases/{id}/bought", await CsrfAsync(client));
        Assert.Equal("/?notice=purchase-bought", done.Headers.Location!.OriginalString);
        Assert.DoesNotContain("I bought it", await client.GetStringAsync("/"));
    }

    [Fact]
    public async Task Setup_page_lists_redirect_uris()
    {
        var client = await SignedInClientAsync("setupuser");
        string page = await client.GetStringAsync("/setup");
        Assert.Contains("https://accounts.test/link/onedrive/callback", page);
        Assert.Contains("https://accounts.test/link/youtube/callback", page);
        Assert.Contains("ONEDRIVE_CLIENT_ID", page);
    }
}

public class AppleMusicTokenTests
{
    [Fact]
    public void Developer_token_is_a_valid_ES256_JWT()
    {
        using var key = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
        string pem = key.ExportPkcs8PrivateKeyPem();
        var now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);

        string jwt = AppleMusicTokens.CreateDeveloperToken("TEAM123456", "KEY1234567", pem, now, TimeSpan.FromHours(12));

        string[] parts = jwt.Split('.');
        Assert.Equal(3, parts.Length);
        var header = JsonDocument.Parse(WebEncoders.Base64UrlDecode(parts[0])).RootElement;
        Assert.Equal("ES256", header.GetProperty("alg").GetString());
        Assert.Equal("KEY1234567", header.GetProperty("kid").GetString());
        var claims = JsonDocument.Parse(WebEncoders.Base64UrlDecode(parts[1])).RootElement;
        Assert.Equal("TEAM123456", claims.GetProperty("iss").GetString());
        Assert.Equal(1_800_000_000 + 12 * 3600, claims.GetProperty("exp").GetInt64());
        Assert.True(key.VerifyData(Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]),
            WebEncoders.Base64UrlDecode(parts[2]), System.Security.Cryptography.HashAlgorithmName.SHA256));
    }

    [Fact]
    public void Pkce_challenge_matches_RFC_7636_example()
    {
        // RFC 7636 appendix B.
        Assert.Equal("E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM", Pkce.Challenge("dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk"));
    }
}

public class MusicBrainzMatcherTests
{
    [Fact]
    public void Rate_limits_are_recognized()
    {
        Assert.True(MusicBrainzMatcher.IsBusy(new HttpRequestException("MusicBrainz still busy after 3 retries: https://musicbrainz.org/ws/2/recording/")));
        Assert.True(MusicBrainzMatcher.IsBusy(new HttpRequestException("x", null, HttpStatusCode.ServiceUnavailable)));
        Assert.True(MusicBrainzMatcher.IsBusy(new InvalidOperationException("wrapped", new HttpRequestException("x", null, HttpStatusCode.TooManyRequests))));
        Assert.False(MusicBrainzMatcher.IsBusy(new HttpRequestException("Name or service not known")));
    }

    [Fact]
    public void Lucene_phrases_are_escaped() =>
        Assert.Equal("\"AC\\\\DC \\\"Live\\\"\"", MusicBrainzMatcher.Quote("AC\\DC \"Live\""));
}
