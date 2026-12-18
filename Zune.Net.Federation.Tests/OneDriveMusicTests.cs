using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using MongoDB.Bson;
using MongoDB.Driver;
using Zune.Net.Music;
using Xunit;
using static Zune.Net.Federation.Tests.LinkedAccountsTests;

namespace Zune.Net.Federation.Tests;

/// <summary>Phase 1: the OneDrive music index and downloads of bought songs from it.</summary>
public class OneDriveMusicTests(FederationFixture fx) : IClassFixture<FederationFixture>
{
    async Task<(HttpClient Client, string Csrf, Guid MemberId)> LinkOneDriveAsync(string userName)
    {
        var client = await SignedInClientAsync(fx, userName);
        string csrf = await CsrfAsync(client);
        var start = await PostFormAsync(client, "/link/onedrive/start", csrf);
        string state = QueryHelpers.ParseQuery(start.Headers.Location!.Query)["state"]!;
        await client.GetAsync($"/link/onedrive/callback?code=x&state={Uri.EscapeDataString(state)}");
        await PostFormAsync(client, "/link/onedrive/folder", csrf, ("folder", "Music"));
        var link = await fx.Database.GetCollection<BsonDocument>("LinkedAccounts")
            .Find(new BsonDocument("_id", $"{userName}|onedrive")).FirstAsync();
        return (client, csrf, Guid.Parse(link["MemberId"].AsString));
    }

    HttpClient Api()
    {
        var api = fx.Factory.CreateClient();
        api.DefaultRequestHeaders.Add("X-Zune-Admin-Key", FederationFixture.AdminKey);
        return api;
    }

    [Fact]
    public async Task Scan_indexes_the_music_folder_then_reads_only_changes()
    {
        var (client, csrf, _) = await LinkOneDriveAsync("scanuser");

        var scan = await PostFormAsync(client, "/link/onedrive/scan", csrf);
        Assert.Equal("/?notice=scanned", scan.Headers.Location!.OriginalString);
        string page = WebUtility.HtmlDecode(await client.GetStringAsync("/"));
        Assert.Contains("Music: 3 song(s) in /Music, scanned", page);

        var tracks = fx.Database.GetCollection<BsonDocument>("OneDriveTracks");
        // No tags: artist and album come from the folders, the title from the file name.
        var bells = await tracks.Find(new BsonDocument("_id", "scanuser|bells")).FirstAsync();
        Assert.Equal("AC DC", bells["Artist"].AsString);
        Assert.Equal("Back in Black", bells["Album"].AsString);
        Assert.Equal("Hells Bells", bells["Title"].AsString);
        // Tags from Graph's audio facet win.
        var balls = await tracks.Find(new BsonDocument("_id", "scanuser|balls")).FirstAsync();
        Assert.Equal("Accept", balls["Artist"].AsString);
        Assert.Equal(345000, balls["DurationMs"].ToInt64());
        Assert.Equal(0, await tracks.CountDocumentsAsync(new BsonDocument("_id", "scanuser|cover")));

        var again = await Api().PostAsync("/api/users/scanuser/onedrive/scan", null);
        var result = await again.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("3 song(s) in /Music (1 new or changed, 1 removed).", result.GetProperty("result").GetString());
        Assert.Equal(0, await tracks.CountDocumentsAsync(new BsonDocument("_id", "scanuser|bells")));
        var shoot = await tracks.Find(new BsonDocument("_id", "scanuser|shoot")).FirstAsync();
        Assert.Equal("Shoot to Thrill", shoot["Title"].AsString);
        Assert.Equal("AC DC", shoot["Artist"].AsString);
    }

    [Fact]
    public async Task Bought_songs_download_from_OneDrive_with_a_ticket()
    {
        var (client, csrf, memberId) = await LinkOneDriveAsync("buyuser");
        await PostFormAsync(client, "/link/onedrive/scan", csrf);
        var api = Api();
        var song = Guid.NewGuid();

        Assert.Equal(HttpStatusCode.Forbidden,
            (await fx.Factory.CreateClient().PostAsJsonAsync($"/api/members/{memberId}/downloads", new { trackId = song })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await api.PostAsJsonAsync($"/api/members/{Guid.NewGuid()}/downloads", new { trackId = song })).StatusCode);

        var created = await api.PostAsJsonAsync($"/api/members/{memberId}/downloads", new { trackId = song });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        string ticket = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("ticket").GetString()!;

        string Url(Guid id, string artist, string title) =>
            $"/api/downloads/{ticket}/{id}?artist={Uri.EscapeDataString(artist)}&title={Uri.EscapeDataString(title)}&album=&durationMs=344000";

        var file = await api.GetAsync(Url(song, "Accept", "Balls to the Wall (Remastered)"));
        Assert.Equal(HttpStatusCode.OK, file.StatusCode);
        Assert.Equal("audio/mpeg", file.Content.Headers.ContentType!.MediaType);
        Assert.Equal("MP3DATA-balls", await file.Content.ReadAsStringAsync());

        var request = new HttpRequestMessage(HttpMethod.Get, Url(song, "Accept", "Balls to the Wall"));
        request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 6);
        var part = await api.SendAsync(request);
        Assert.Equal(HttpStatusCode.PartialContent, part.StatusCode);
        Assert.Equal("MP3DATA", await part.Content.ReadAsStringAsync());
        Assert.Equal("bytes 0-6/13", part.Content.Headers.ContentRange!.ToString());

        // The ticket is for one song only; other artists don't match; DRM WMA isn't served.
        Assert.Equal(HttpStatusCode.NotFound, (await api.GetAsync(Url(Guid.NewGuid(), "Accept", "Balls to the Wall"))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await api.GetAsync(Url(song, "Queen", "Balls to the Wall"))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await api.GetAsync(Url(song, "Accept", "Fast as a Shark"))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await api.GetAsync($"/api/downloads/not-a-ticket/{song}?artist=Accept&title=Balls")).StatusCode);

        // Unlinking forgets the index, so no more tickets.
        await PostFormAsync(client, "/link/onedrive/unlink", csrf);
        Assert.Equal(0, await fx.Database.GetCollection<BsonDocument>("OneDriveTracks").CountDocumentsAsync(new BsonDocument("UserName", "buyuser")));
        Assert.Equal(HttpStatusCode.NotFound,
            (await api.PostAsJsonAsync($"/api/members/{memberId}/downloads", new { trackId = song })).StatusCode);
    }

    [Fact]
    public void Matching_prefers_the_same_artist_and_album()
    {
        var files = new[]
        {
            new Candidate("Queen", "", "Greatest Hits", "Under Pressure", 240, ".mp3"),
            new Candidate("Queen & David Bowie", "", "Hot Space", "Under Pressure", 248, ".wma"),
            new Candidate("Vanilla Ice", "", "To the Extreme", "Ice Ice Baby", 270, ".mp3"),
        };
        Assert.Equal("Hot Space", MusicMatch.Best(files, "Queen", "Under Pressure", "Hot Space", TimeSpan.FromSeconds(248))!.Album);
        Assert.Equal("Greatest Hits", MusicMatch.Best(files, "Queen", "Under Pressure", "", TimeSpan.FromSeconds(241))!.Album);
        Assert.Null(MusicMatch.Best(files, "David Bowie", "Under Pressure", "", TimeSpan.Zero));
        Assert.Equal(new[] { "under pressure", "under pressure live" }.Reverse(), MusicMatch.TitleKeys("Under Pressure (Live)"));
    }

    record Candidate(string Artist, string AlbumArtist, string Album, string Title, int Seconds, string Extension) : MusicMatch.ICandidate
    {
        public TimeSpan Duration => TimeSpan.FromSeconds(Seconds);
    }
}
