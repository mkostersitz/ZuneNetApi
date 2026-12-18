using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Options;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;
using Zune.DB;
using Zune.Net.Federation.Providers;
using Zune.Net.Music;

namespace Zune.Net.Federation.Music;

/// <summary>One music file in a linked OneDrive, as indexed from Graph (no tokens, no file contents).</summary>
public class OneDriveTrack : MusicMatch.ICandidate
{
    /// <summary><c>{userName}|{driveItemId}</c>.</summary>
    [BsonId]
    public string Id { get; set; } = null!;
    public string UserName { get; set; } = null!;
    public string ItemId { get; set; } = null!;
    public string? ParentId { get; set; }
    public string Name { get; set; } = null!;
    public string Artist { get; set; } = "";
    public string AlbumArtist { get; set; } = "";
    public string Album { get; set; } = "";
    public string Title { get; set; } = "";
    public long DurationMs { get; set; }
    public long Size { get; set; }
    public string ContentType { get; set; } = "audio/mpeg";

    /// <summary>Normalized title keys (<see cref="MusicMatch.TitleKeys"/>), what a song is looked up by.</summary>
    public List<string> TitleKeys { get; set; } = new();

    [BsonIgnore]
    public TimeSpan Duration => TimeSpan.FromMilliseconds(DurationMs);

    [BsonIgnore]
    public string Extension => Path.GetExtension(Name).ToLowerInvariant();
}

/// <summary>Where the OneDrive music index of one Zune account stands.</summary>
public class OneDriveSync
{
    /// <summary>The Zune user name.</summary>
    [BsonId]
    public string UserName { get; set; } = null!;
    public Guid MemberId { get; set; }

    /// <summary>The drive item id of the music folder the index covers; a different folder starts over.</summary>
    public string? FolderId { get; set; }
    public string? FolderPath { get; set; }

    /// <summary>Graph's delta link: the next scan only reads what changed since.</summary>
    public string? DeltaLink { get; set; }

    /// <summary>Folders under the music folder (id → name, parent), for files without tags.</summary>
    public Dictionary<string, FolderRef> Folders { get; set; } = new();

    public int TrackCount { get; set; }
    public DateTime? LastScan { get; set; }
    public DateTime? LastFullScan { get; set; }
    public string? LastError { get; set; }
}

public class FolderRef
{
    public string Name { get; set; } = "";
    public string? ParentId { get; set; }
}

/// <summary>
/// A download handed to the Zune software by commerce asset/location: lets the catalog fetch
/// one bought song from this account's OneDrive. Random, short-lived, and only redeemable
/// through the admin-key API.
/// </summary>
public class DownloadTicket
{
    [BsonId]
    public string Id { get; set; } = null!;
    public string UserName { get; set; } = null!;
    public Guid TrackId { get; set; }
    public DateTime Created { get; set; }
}

/// <summary>MongoDB storage for the OneDrive music index and download tickets.</summary>
public class OneDriveMusicStore
{
    public static readonly TimeSpan TicketLifetime = TimeSpan.FromDays(7);

    readonly IMongoCollection<OneDriveTrack> _tracks;
    readonly IMongoCollection<OneDriveSync> _syncs;
    readonly IMongoCollection<DownloadTicket> _tickets;

    public OneDriveMusicStore(IOptions<ZuneNetContextSettings> settings)
        : this(new MongoClient(settings.Value.ConnectionString).GetDatabase(settings.Value.DatabaseName))
    {
    }

    public OneDriveMusicStore(IMongoDatabase database)
    {
        _tracks = database.GetCollection<OneDriveTrack>("OneDriveTracks");
        _syncs = database.GetCollection<OneDriveSync>("OneDriveSyncs");
        _tickets = database.GetCollection<DownloadTicket>("OneDriveDownloadTickets");
    }

    public async Task EnsureIndexesAsync()
    {
        await _tracks.Indexes.CreateOneAsync(new CreateIndexModel<OneDriveTrack>(
            Builders<OneDriveTrack>.IndexKeys.Ascending(t => t.UserName).Ascending(t => t.TitleKeys)));
        await _tickets.Indexes.CreateOneAsync(new CreateIndexModel<DownloadTicket>(
            Builders<DownloadTicket>.IndexKeys.Ascending(t => t.Created),
            new CreateIndexOptions { ExpireAfter = TicketLifetime }));
    }

    public async Task<OneDriveSync?> GetSyncAsync(string userName) =>
        await _syncs.Find(s => s.UserName == userName).FirstOrDefaultAsync();

    public Task SaveSyncAsync(OneDriveSync sync) =>
        _syncs.ReplaceOneAsync(s => s.UserName == sync.UserName, sync, new ReplaceOptions { IsUpsert = true });

    public async Task<OneDriveSync?> GetSyncByMemberAsync(Guid memberId) =>
        await _syncs.Find(s => s.MemberId == memberId).FirstOrDefaultAsync();

    public async Task SaveTracksAsync(IEnumerable<OneDriveTrack> tracks)
    {
        var writes = tracks.Select(t => (WriteModel<OneDriveTrack>)new ReplaceOneModel<OneDriveTrack>(
            Builders<OneDriveTrack>.Filter.Eq(x => x.Id, t.Id), t) { IsUpsert = true }).ToList();
        if (writes.Count > 0)
            await _tracks.BulkWriteAsync(writes, new BulkWriteOptions { IsOrdered = false });
    }

    public Task DeleteTracksAsync(string userName, IEnumerable<string> itemIds)
    {
        var ids = itemIds.Select(i => $"{userName}|{i}").ToList();
        return ids.Count == 0 ? Task.CompletedTask : _tracks.DeleteManyAsync(t => ids.Contains(t.Id));
    }

    public async Task<List<OneDriveTrack>> ListTracksAsync(string userName) =>
        await _tracks.Find(t => t.UserName == userName).ToListAsync();

    public async Task<List<OneDriveTrack>> FindByTitleKeysAsync(string userName, IEnumerable<string> keys)
    {
        var list = keys.ToList();
        return await _tracks.Find(t => t.UserName == userName && t.TitleKeys.Any(k => list.Contains(k))).ToListAsync();
    }

    public async Task<int> CountTracksAsync(string userName) =>
        (int)await _tracks.CountDocumentsAsync(t => t.UserName == userName);

    /// <summary>Forgets a user's index (unlink, or a different music folder).</summary>
    public async Task ClearAsync(string userName, bool keepSync = false)
    {
        await _tracks.DeleteManyAsync(t => t.UserName == userName);
        if (!keepSync)
            await _syncs.DeleteOneAsync(s => s.UserName == userName);
    }

    public async Task<string> AddTicketAsync(string userName, Guid trackId)
    {
        var ticket = new DownloadTicket
        {
            Id = Pkce.Base64Url(RandomNumberGenerator.GetBytes(24)),
            UserName = userName,
            TrackId = trackId,
            Created = DateTime.UtcNow,
        };
        await _tickets.InsertOneAsync(ticket);
        return ticket.Id;
    }

    public async Task<DownloadTicket?> GetTicketAsync(string id)
    {
        var ticket = await _tickets.Find(t => t.Id == id).FirstOrDefaultAsync();
        return ticket != null && ticket.Created > DateTime.UtcNow - TicketLifetime ? ticket : null;
    }
}

/// <summary>
/// Phase 1 of the streaming-sources spec: indexes the music folder of each linked OneDrive
/// (Graph delta queries, tags from the audio facet) and opens a matched file for download.
/// See docs/linked-accounts.md and docs/protocol/music-downloads.md.
/// </summary>
public class OneDriveMusic(OneDriveMusicStore music, FederationStore store, LinkService links, OAuthClient oauth,
    ILogger<OneDriveMusic> log)
{
    public const string Graph = "https://graph.microsoft.com/v1.0";
    const string DeltaSelect = "id,name,size,file,folder,audio,deleted,parentReference";

    /// <summary>A full scan (not just changes) at least this often, to catch anything delta missed.</summary>
    public static readonly TimeSpan FullScanEvery = TimeSpan.FromDays(7);

    static readonly Dictionary<string, string> s_types = new(StringComparer.OrdinalIgnoreCase)
    {
        [".mp3"] = "audio/mpeg",
        [".wma"] = "audio/x-ms-wma",
        [".m4a"] = "audio/mp4",
    };

    public static bool IsMusicFile(string name) => s_types.ContainsKey(Path.GetExtension(name));

    /// <summary>The music folder to index: the chosen one, else OneDrive's Music special folder, else /Music.</summary>
    async Task<(string? Id, string? Path, string? Error)> ResolveFolderAsync(LinkedAccount link, CancellationToken ct)
    {
        string? chosen = link.Options.GetValueOrDefault(LinkService.MusicFolderOption);
        var urls = !string.IsNullOrEmpty(chosen)
            ? new[] { LinkService.FolderUrl(chosen) }
            : new[] { $"{Graph}/me/drive/special/music", LinkService.FolderUrl(LinkService.DefaultMusicFolder) };
        int status = 0;
        foreach (string url in urls)
        {
            string bare = url.Split('?')[0] + "?$select=id,name,parentReference";
            (status, var json) = await oauth.GetJsonAsync(bare, link.AccessToken!, ct: ct);
            if (status is >= 200 and < 300 && json is { } j && ProviderCatalog.Str(j, "id") is { } id)
                return (id, FolderPath(j), null);
            if (status != 404)
                break;
        }
        return (null, null, status == 404
            ? (string.IsNullOrEmpty(chosen) ? "No Music folder on this OneDrive. Choose one in the Music folder box." : "The chosen Music folder wasn't found.")
            : $"OneDrive answered HTTP {status}.");
    }

    static string FolderPath(JsonElement item)
    {
        string name = ProviderCatalog.Str(item, "name") ?? "";
        string? parent = item.TryGetProperty("parentReference", out var p) ? ProviderCatalog.Str(p, "path") : null;
        string prefix = parent is { } path && path.IndexOf("root:", StringComparison.Ordinal) is int i and >= 0
            ? path[(i + 5)..].TrimEnd('/') : "";
        return prefix + "/" + name;
    }

    /// <summary>
    /// Brings one account's index up to date. Reads only changes since the last scan unless
    /// <paramref name="full"/> is set, the folder changed, or the last full scan is old.
    /// Returns a one-line result for the page.
    /// </summary>
    public async Task<string> ScanAsync(string userName, bool full = false, CancellationToken ct = default)
    {
        var sync = await music.GetSyncAsync(userName) ?? new OneDriveSync { UserName = userName };
        string result;
        try
        {
            var link = await links.GetFreshAsync(userName, "onedrive", ct);
            if (link == null)
                return "OneDrive isn't linked, or has to be linked again.";
            sync.MemberId = link.MemberId;

            var (folderId, folderPath, error) = await ResolveFolderAsync(link, ct);
            if (folderId == null)
            {
                sync.LastError = error;
                sync.LastScan = DateTime.UtcNow;
                await music.SaveSyncAsync(sync);
                return error!;
            }

            if (folderId != sync.FolderId || full || sync.DeltaLink == null
                || sync.LastFullScan == null || sync.LastFullScan < DateTime.UtcNow - FullScanEvery)
            {
                await music.ClearAsync(userName, keepSync: true);
                sync.FolderId = folderId;
                sync.DeltaLink = null;
                sync.Folders = new();
                full = true;
            }
            sync.FolderPath = folderPath;

            string url = sync.DeltaLink ?? $"{Graph}/me/drive/items/{Uri.EscapeDataString(folderId)}/delta?$select={DeltaSelect}";
            int changed = 0, removed = 0;
            while (true)
            {
                var (status, json) = await oauth.GetJsonAsync(url, link.AccessToken!, ct: ct);
                if (status == 410 && !full)
                {
                    // The delta link expired: start over with a full scan.
                    return await ScanAsync(userName, full: true, ct);
                }
                if (status is < 200 or >= 300 || json is not { } page)
                    throw new HttpRequestException($"OneDrive answered HTTP {status} while listing the music folder.");

                var add = new List<OneDriveTrack>();
                var gone = new List<string>();
                var newFolders = new List<string>();
                foreach (var item in page.TryGetProperty("value", out var v) ? v.EnumerateArray() : default)
                {
                    string? id = ProviderCatalog.Str(item, "id");
                    if (id == null)
                        continue;
                    string? parentId = item.TryGetProperty("parentReference", out var pr) ? ProviderCatalog.Str(pr, "id") : null;
                    string name = ProviderCatalog.Str(item, "name") ?? "";
                    if (item.TryGetProperty("deleted", out _))
                    {
                        gone.Add(id);
                        sync.Folders.Remove(id);
                        continue;
                    }
                    if (item.TryGetProperty("folder", out _))
                    {
                        if (id != folderId)
                            sync.Folders[id] = new FolderRef { Name = name, ParentId = parentId };
                        continue;
                    }
                    if (!item.TryGetProperty("file", out _) || !IsMusicFile(name))
                        continue;
                    add.Add(ReadTrack(userName, id, parentId, name, item));
                }

                foreach (var t in add)
                    FillFromFolders(t, sync.Folders, folderId);
                await music.DeleteTracksAsync(userName, gone);
                await music.SaveTracksAsync(add);
                changed += add.Count;
                removed += gone.Count;

                if (ProviderCatalog.Str(page, "@odata.nextLink") is { } next)
                {
                    url = next;
                    continue;
                }
                sync.DeltaLink = ProviderCatalog.Str(page, "@odata.deltaLink");
                break;
            }

            sync.TrackCount = await music.CountTracksAsync(userName);
            sync.LastScan = DateTime.UtcNow;
            if (full)
                sync.LastFullScan = sync.LastScan;
            sync.LastError = null;
            result = full
                ? $"Indexed {sync.TrackCount} song(s) in {folderPath}."
                : $"{sync.TrackCount} song(s) in {folderPath} ({changed} new or changed, {removed} removed).";
            log.LogInformation("OneDrive music for {User}: {Result}", userName, result);
        }
        catch (Exception ex) when (ex is HttpRequestException or OAuthException or TaskCanceledException)
        {
            result = "Scan failed: " + ex.Message;
            sync.LastError = result;
            sync.LastScan = DateTime.UtcNow;
            log.LogWarning(ex, "OneDrive music scan for {User} failed", userName);
        }
        await music.SaveSyncAsync(sync);
        return result;
    }

    static OneDriveTrack ReadTrack(string userName, string id, string? parentId, string name, JsonElement item)
    {
        var track = new OneDriveTrack
        {
            Id = $"{userName}|{id}",
            UserName = userName,
            ItemId = id,
            ParentId = parentId,
            Name = name,
            Size = ProviderCatalog.Int(item, "size"),
            ContentType = s_types[Path.GetExtension(name)],
        };
        if (item.TryGetProperty("audio", out var audio))
        {
            track.Artist = ProviderCatalog.Str(audio, "artist") ?? "";
            track.AlbumArtist = ProviderCatalog.Str(audio, "albumArtist") ?? "";
            track.Album = ProviderCatalog.Str(audio, "album") ?? "";
            track.Title = ProviderCatalog.Str(audio, "title") ?? "";
            track.DurationMs = ProviderCatalog.Int(audio, "duration");
        }
        if (string.IsNullOrWhiteSpace(track.Title))
            track.Title = MusicMatch.TitleFromFileName(Path.GetFileNameWithoutExtension(name));
        return track;
    }

    /// <summary>Files without tags: Artist/Album/NN Title.ext under the music folder, like the server's own music folder.</summary>
    static void FillFromFolders(OneDriveTrack track, Dictionary<string, FolderRef> folders, string root)
    {
        string? albumDir = null, artistDir = null;
        if (track.ParentId != null && track.ParentId != root && folders.TryGetValue(track.ParentId, out var album))
        {
            albumDir = album.Name;
            if (album.ParentId != null && album.ParentId != root && folders.TryGetValue(album.ParentId, out var artist))
                artistDir = artist.Name;
        }
        if (string.IsNullOrWhiteSpace(track.Album))
            track.Album = albumDir ?? "";
        if (string.IsNullOrWhiteSpace(track.AlbumArtist))
            track.AlbumArtist = artistDir ?? "";
        if (string.IsNullOrWhiteSpace(track.Artist))
            track.Artist = track.AlbumArtist;
        track.TitleKeys = MusicMatch.TitleKeys(track.Title).ToList();
    }

    /// <summary>The account's file for a catalog song, or null.</summary>
    public async Task<OneDriveTrack?> FindAsync(string userName, string? artist, string? title, string? album, TimeSpan duration)
    {
        var keys = MusicMatch.TitleKeys(title ?? "").ToList();
        if (keys.Count == 0)
            return null;
        var candidates = await music.FindByTitleKeysAsync(userName, keys);
        return candidates.Count == 0 ? null : MusicMatch.Best(candidates, artist ?? "", title ?? "", album ?? "", duration);
    }

    /// <summary>
    /// Opens a file for streaming: asks Graph for its short-lived download URL, then fetches
    /// that (passing any Range on). WMA files under Windows Media DRM come back as null.
    /// </summary>
    public async Task<HttpResponseMessage?> OpenAsync(string userName, OneDriveTrack track, string? range, CancellationToken ct = default)
    {
        var link = await links.GetFreshAsync(userName, "onedrive", ct);
        if (link == null)
            return null;
        var (status, json) = await oauth.GetJsonAsync(
            $"{Graph}/me/drive/items/{Uri.EscapeDataString(track.ItemId)}?$select=id,@microsoft.graph.downloadUrl",
            link.AccessToken!, ct: ct);
        if (status is < 200 or >= 300 || json is not { } item || ProviderCatalog.Str(item, "@microsoft.graph.downloadUrl") is not { } url)
        {
            log.LogWarning("OneDrive item {Item} for {User}: HTTP {Status}", track.ItemId, userName, status);
            return null;
        }

        if (track.Extension == ".wma")
        {
            using var head = await oauth.OpenAsync(url, "bytes=0-65535", ct);
            byte[] bytes = await head.Content.ReadAsByteArrayAsync(ct);
            if (MusicMatch.IsProtectedAsf(bytes))
            {
                log.LogInformation("OneDrive file {Name} for {User} has Windows Media DRM; not serving it", track.Name, userName);
                return null;
            }
        }

        var response = await oauth.OpenAsync(url, range, ct);
        if (!response.IsSuccessStatusCode)
        {
            log.LogWarning("OneDrive download of {Item} for {User}: HTTP {Status}", track.ItemId, userName, (int)response.StatusCode);
            response.Dispose();
            return null;
        }
        return response;
    }

    /// <summary>Forgets an account's index, e.g. on unlink.</summary>
    public Task ForgetAsync(string userName) => music.ClearAsync(userName);
}

/// <summary>Keeps every linked OneDrive's music index current (changes only, every 30 minutes).</summary>
public class OneDriveIndexService(IServiceProvider services, ILogger<OneDriveIndexService> log) : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Let the service start (and Mongo come up) before the first pass.
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        using var timer = new PeriodicTimer(Interval);
        do
        {
            try
            {
                var store = services.GetRequiredService<FederationStore>();
                using var scope = services.CreateScope();
                var onedrive = scope.ServiceProvider.GetRequiredService<OneDriveMusic>();
                foreach (var userName in await store.ListUsersWithAsync("onedrive"))
                    await onedrive.ScanAsync(userName, ct: stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogWarning(ex, "OneDrive music pass failed");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
