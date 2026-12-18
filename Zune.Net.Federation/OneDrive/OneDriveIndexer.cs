using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Zune.DB;
using Zune.DB.Models;
using Zune.Net.Federation.Providers;

namespace Zune.Net.Federation.OneDrive;

/// <summary>
/// Phase 1 of the streaming-sources spec: indexes a linked OneDrive's music, pictures and
/// videos folders into MongoDB (<see cref="OneDriveItem"/>). Uses Graph delta queries, so
/// after the first scan only changes are read. Songs' files are then read for MusicBrainz ids
/// (as Picard tags them) and, for WMA, Windows Media DRM; songs without ids are looked up on
/// MusicBrainz, so they can be listed as downloadable in Zune.
/// </summary>
public class OneDriveIndexer(OneDriveStore store, LinkService links, OAuthClient oauth,
    MusicBrainzMatcher matcher, ILogger<OneDriveIndexer> log)
{
    public const string Service = "onedrive";
    const string Graph = "https://graph.microsoft.com/v1.0";
    const string Select = "id,name,size,file,folder,audio,photo,image,video,deleted,parentReference,lastModifiedDateTime";

    /// <summary>OneDrive option: the folder that holds the user's videos (default /Videos).</summary>
    public const string VideosFolderOption = "videosFolder";
    public const string DefaultVideosFolder = "Videos";

    /// <summary>OneDrive option: the folder that holds the user's pictures (default: the Pictures special folder).</summary>
    public const string PhotosFolderOption = "photosFolder";

    /// <summary>Songs whose files are read for tags per scan; the rest wait for the next one.</summary>
    public int TagReadsPerScan { get; set; } = 1000;

    /// <summary>Songs looked up on MusicBrainz per scan; the rest wait for the next one.</summary>
    public int MatchesPerScan { get; set; } = 250;

    /// <summary>Busy spells (each a <see cref="MusicBrainzMatcher.BusyPause"/>) one scan waits out.</summary>
    const int MaxBusyPauses = 3;

    static readonly HashSet<string> s_audio = new(StringComparer.OrdinalIgnoreCase) { ".mp3", ".wma", ".m4a" };
    static readonly HashSet<string> s_photo = new(StringComparer.OrdinalIgnoreCase) { ".jpg", ".jpeg", ".png", ".gif", ".bmp" };
    static readonly HashSet<string> s_video = new(StringComparer.OrdinalIgnoreCase) { ".wmv", ".mp4", ".m4v", ".avi", ".mov" };

    // ASF Content Encryption Object and Extended Content Encryption Object (little-endian GUIDs).
    static readonly byte[] s_asfEncryption = Guid.Parse("2211b3fb-bd23-11d2-b4b7-00a0c955fc6e").ToByteArray();
    static readonly byte[] s_asfExtEncryption = Guid.Parse("298ae614-2622-4c17-b935-dae07ee9289c").ToByteArray();

    public record ScanResult(long Songs, long Photos, long Videos, long Matched, string? Error);

    /// <summary>Indexes one user's OneDrive. Never throws for provider errors; they are saved per kind.</summary>
    public async Task<ScanResult> ScanAsync(string userName, CancellationToken ct = default)
    {
        var link = await links.GetFreshAsync(userName, Service, ct);
        if (link?.AccessToken == null)
            return new ScanResult(0, 0, 0, 0, "OneDrive is not linked, or has to be linked again.");

        string? firstError = null;
        foreach (var kind in new[] { OneDriveKind.Music, OneDriveKind.Photo, OneDriveKind.Video })
        {
            var state = await store.GetStateAsync(userName, kind);
            try
            {
                link = await links.GetFreshAsync(userName, Service, ct) ?? link;
                await ScanKindAsync(link, kind, state, ct);
                state.LastError = null;
            }
            catch (Exception ex) when (ex is HttpRequestException or OAuthException or GraphException or JsonException)
            {
                log.LogWarning(ex, "OneDrive {Kind} scan for {User} failed", kind, userName);
                state.LastError = ex.Message;
                firstError ??= ex.Message;
            }
            state.LastScan = DateTime.UtcNow;
            state.Count = await store.CountAsync(userName, kind);
            await store.SaveStateAsync(state);
        }

        await FillTagsFromFoldersAsync(userName);
        await ReadTagsAsync(userName, ct);
        await CheckProtectionAsync(userName, ct);
        await MatchAsync(userName, ct);

        return new ScanResult(
            await store.CountAsync(userName, OneDriveKind.Music),
            await store.CountAsync(userName, OneDriveKind.Photo),
            await store.CountAsync(userName, OneDriveKind.Video),
            await store.CountMatchedAsync(userName),
            firstError);
    }

    /// <summary>Forgets everything indexed for a user (on unlink).</summary>
    public Task ForgetAsync(string userName) => store.DeleteAllAsync(userName);

    // ---- Folders ----

    /// <summary>The folder to index for a kind: the user's choice, else OneDrive's special folder, else a top-level default.</summary>
    async Task<(string Id, string Name)?> ResolveFolderAsync(LinkedAccount link, string kind, CancellationToken ct)
    {
        string? chosen = kind switch
        {
            OneDriveKind.Music => link.Options.GetValueOrDefault(LinkService.MusicFolderOption),
            OneDriveKind.Photo => link.Options.GetValueOrDefault(PhotosFolderOption),
            OneDriveKind.Video => link.Options.GetValueOrDefault(VideosFolderOption),
            _ => null,
        };
        var tries = new List<string>();
        if (!string.IsNullOrEmpty(chosen))
            tries.Add(PathUrl(chosen));
        else
        {
            if (kind == OneDriveKind.Music) { tries.Add($"{Graph}/me/drive/special/music"); tries.Add(PathUrl(LinkService.DefaultMusicFolder)); }
            if (kind == OneDriveKind.Photo) tries.Add($"{Graph}/me/drive/special/photos");
            if (kind == OneDriveKind.Video) tries.Add(PathUrl(DefaultVideosFolder));
        }

        foreach (var url in tries)
        {
            var (status, json) = await oauth.GetJsonAsync(url + "?$select=id,name,folder", link.AccessToken!, ct: ct);
            if (status == 404)
                continue;
            if (status is < 200 or >= 300 || json is not { } j)
                throw new GraphException($"OneDrive answered HTTP {status} for the {kind} folder.");
            if (!j.TryGetProperty("folder", out _))
                throw new GraphException($"The {kind} folder \"{ProviderCatalog.Str(j, "name")}\" is a file, not a folder.");
            string id = ProviderCatalog.Str(j, "id") ?? throw new GraphException($"OneDrive gave no id for the {kind} folder.");
            return (id, ProviderCatalog.Str(j, "name") ?? "");
        }
        return null;
    }

    static string PathUrl(string folder)
    {
        string path = string.Join('/', folder.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.EscapeDataString));
        return $"{Graph}/me/drive/root:/{path}:";
    }

    async Task ScanKindAsync(LinkedAccount link, string kind, OneDriveIndexState state, CancellationToken ct)
    {
        var folder = await ResolveFolderAsync(link, kind, ct);
        if (folder == null)
        {
            // No such folder (yet): nothing to index, and anything indexed before is gone.
            if (state.FolderId != null)
                await store.DeleteKindAsync(link.UserName, kind);
            state.FolderId = state.FolderName = state.DeltaLink = null;
            return;
        }

        if (state.FolderId != folder.Value.Id)
        {
            // A different folder (chosen on the page, or OneDrive's special folder moved): start over.
            await store.DeleteKindAsync(link.UserName, kind);
            state.FolderId = folder.Value.Id;
            state.DeltaLink = null;
        }
        state.FolderName = folder.Value.Name;

        string? url = state.DeltaLink ?? $"{Graph}/me/drive/items/{Uri.EscapeDataString(folder.Value.Id)}/delta?$select={Select}";
        int pages = 0;
        while (url != null)
        {
            ct.ThrowIfCancellationRequested();
            var (status, json) = await oauth.GetJsonAsync(url, link.AccessToken!, ct: ct);
            if (status == 410 && state.DeltaLink != null)
            {
                // The delta link expired: Graph wants a full resync.
                log.LogInformation("OneDrive {Kind} delta for {User} expired; resyncing", kind, link.UserName);
                await store.DeleteKindAsync(link.UserName, kind);
                state.DeltaLink = null;
                url = $"{Graph}/me/drive/items/{Uri.EscapeDataString(folder.Value.Id)}/delta?$select={Select}";
                continue;
            }
            if (status is < 200 or >= 300 || json is not { } page)
                throw new GraphException($"OneDrive answered HTTP {status} while listing the {kind} folder.");

            if (page.TryGetProperty("value", out var values))
                foreach (var value in values.EnumerateArray())
                    await ApplyAsync(link, kind, folder.Value.Id, value);

            pages++;
            url = ProviderCatalog.Str(page, "@odata.nextLink");
            if (url == null)
                state.DeltaLink = ProviderCatalog.Str(page, "@odata.deltaLink");
        }
        log.LogInformation("OneDrive {Kind} for {User}: read {Pages} page(s) from \"{Folder}\"", kind, link.UserName, pages, folder.Value.Name);
    }

    /// <summary>Applies one item from a delta page.</summary>
    internal async Task ApplyAsync(LinkedAccount link, string kind, string rootId, JsonElement value)
    {
        string? itemId = ProviderCatalog.Str(value, "id");
        if (itemId == null || itemId == rootId)
            return;

        if (value.TryGetProperty("deleted", out _))
        {
            await store.DeleteItemAsync(link.UserName, itemId);
            return;
        }

        string name = ProviderCatalog.Str(value, "name") ?? "";
        string ext = Path.GetExtension(name);
        string? parentId = value.TryGetProperty("parentReference", out var parent) ? ProviderCatalog.Str(parent, "id") : null;

        string? itemKind = null;
        if (value.TryGetProperty("folder", out _))
            itemKind = OneDriveKind.Folder;
        else if (value.TryGetProperty("file", out _))
        {
            itemKind = kind switch
            {
                OneDriveKind.Music when s_audio.Contains(ext) => OneDriveKind.Music,
                OneDriveKind.Photo when s_photo.Contains(ext) => OneDriveKind.Photo,
                OneDriveKind.Video when s_video.Contains(ext) => OneDriveKind.Video,
                _ => null,
            };
        }

        var existing = await store.GetItemAsync(link.UserName, itemId);
        if (itemKind == null)
        {
            // Not something Zune plays (or renamed to something it doesn't): forget it.
            if (existing != null)
                await store.DeleteItemAsync(link.UserName, itemId);
            return;
        }

        var item = new OneDriveItem
        {
            Id = OneDriveItem.MakeId(link.UserName, itemId),
            UserName = link.UserName,
            MemberId = link.MemberId,
            ItemId = itemId,
            ParentId = parentId,
            Kind = itemKind,
            Name = name,
            Size = ProviderCatalog.Int(value, "size"),
            MimeType = value.TryGetProperty("file", out var file) ? ProviderCatalog.Str(file, "mimeType") : null,
            Modified = DateTime.TryParse(ProviderCatalog.Str(value, "lastModifiedDateTime"), null,
                System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var m) ? m : null,
            Indexed = existing?.Indexed ?? DateTime.UtcNow,
        };

        if (itemKind == OneDriveKind.Music)
        {
            if (value.TryGetProperty("audio", out var audio))
            {
                item.Artist = Blank(ProviderCatalog.Str(audio, "artist"));
                item.AlbumArtist = Blank(ProviderCatalog.Str(audio, "albumArtist"));
                item.Album = Blank(ProviderCatalog.Str(audio, "album"));
                item.Title = Blank(ProviderCatalog.Str(audio, "title"));
                item.Genre = Blank(ProviderCatalog.Str(audio, "genre"));
                item.TrackNumber = (int)ProviderCatalog.Int(audio, "track");
                item.Year = (int)ProviderCatalog.Int(audio, "year");
                item.DurationMs = ProviderCatalog.Int(audio, "duration");
            }
            item.Title ??= TitleFromFileName(name);
            item.TitleKeys = SongMatcher.TitleKeys(item.Title).ToArray();

            // Keep what was learned about an unchanged song (DRM check, MusicBrainz match).
            if (existing != null && existing.Size == item.Size && existing.Artist == item.Artist
                && existing.Title == item.Title && existing.Album == item.Album)
            {
                item.Protected = existing.Protected;
                item.ProtectionChecked = existing.ProtectionChecked;
                // A changed file may have been tagged since (Picard often keeps the size).
                item.TagsChecked = existing.TagsChecked && existing.Modified == item.Modified;
                item.MatchState = existing.MatchState;
                item.MatchedAt = existing.MatchedAt;
                item.RecordingId = existing.RecordingId;
                item.ReleaseId = existing.ReleaseId;
                item.ReleaseTitle = existing.ReleaseTitle;
                item.ArtistId = existing.ArtistId;
                item.ArtistName = existing.ArtistName;
                // Tags filled from folder names are filled again below.
                item.Artist ??= existing.Artist;
                item.Album ??= existing.Album;
            }
            if (!ext.Equals(".wma", StringComparison.OrdinalIgnoreCase))
                item.ProtectionChecked = true;
        }
        else if (itemKind == OneDriveKind.Video && value.TryGetProperty("video", out var video))
            item.DurationMs = ProviderCatalog.Int(video, "duration");

        await store.SaveItemAsync(item);
    }

    static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    /// <summary>"03 - Money for Nothing.mp3" → "Money for Nothing".</summary>
    internal static string TitleFromFileName(string name) =>
        Regex.Replace(Path.GetFileNameWithoutExtension(name), @"^\d+[\s.\-_]*", "").Trim();

    /// <summary>Songs without tags take album and artist from their folders: Artist/Album/NN Title.ext.</summary>
    internal async Task FillTagsFromFoldersAsync(string userName)
    {
        var untagged = await store.ListUntaggedSongsAsync(userName);
        if (untagged.Count == 0)
            return;
        var folders = (await store.ListFoldersAsync(userName)).ToDictionary(f => f.ItemId);
        foreach (var song in untagged)
        {
            folders.TryGetValue(song.ParentId ?? "", out var albumFolder);
            OneDriveItem? artistFolder = null;
            if (albumFolder != null)
                folders.TryGetValue(albumFolder.ParentId ?? "", out artistFolder);
            bool changed = false;
            if (song.Album == null && albumFolder != null) { song.Album = albumFolder.Name; changed = true; }
            if (song.Artist == null && (song.AlbumArtist ?? artistFolder?.Name) is { } artist) { song.Artist = artist; changed = true; }
            if (song.Title == null) { song.Title = TitleFromFileName(song.Name); song.TitleKeys = SongMatcher.TitleKeys(song.Title).ToArray(); changed = true; }
            if (changed)
                await store.SaveItemAsync(song);
        }
    }

    /// <summary>
    /// Reads songs' own tags for MusicBrainz ids, so songs tagged with Picard (or another
    /// MusicBrainz tagger) need no search. WMA files are checked for DRM from the same bytes.
    /// </summary>
    async Task ReadTagsAsync(string userName, CancellationToken ct)
    {
        int found = 0;
        var songs = await store.ListSongsWithUnreadTagsAsync(userName, TagReadsPerScan);
        foreach (var song in songs)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                string? url = await GetDownloadUrlAsync(userName, song.ItemId, ct);
                if (url != null)
                {
                    var data = await ReadTagBytesAsync(url, song.Extension, song.Size, ct);
                    if (song.Extension == ".wma" && !song.ProtectionChecked)
                    {
                        song.Protected = data.AsSpan().IndexOf(s_asfEncryption) >= 0 || data.AsSpan().IndexOf(s_asfExtEncryption) >= 0;
                        song.ProtectionChecked = true;
                    }
                    if (song.Protected)
                    {
                        song.MatchState = OneDriveMatch.Skipped;
                        song.MatchedAt = DateTime.UtcNow;
                    }
                    else if (TagReader.Read(song.Extension, data) is { RecordingId: { } recording } tags)
                    {
                        // The tagger's ids beat a search by name.
                        song.MatchState = OneDriveMatch.Matched;
                        song.MatchedAt = DateTime.UtcNow;
                        song.RecordingId = recording;
                        song.ReleaseId = tags.ReleaseId;
                        song.ArtistId = tags.ArtistId;
                        song.ReleaseTitle = null;
                        song.ArtistName = null;
                        found++;
                    }
                }
            }
            catch (HttpRequestException ex)
            {
                // The file itself couldn't be read: search by name instead.
                log.LogInformation(ex, "Couldn't read the tags of {Name}", song.Name);
            }
            catch (Exception ex) when (ex is GraphException or OAuthException)
            {
                // OneDrive is refusing (throttling, or the link broke): the rest wait for the next scan.
                log.LogInformation(ex, "Stopped reading {User}'s OneDrive tags", userName);
                break;
            }
            song.TagsChecked = true;
            await store.SaveItemAsync(song);
        }
        if (songs.Count > 0)
            log.LogInformation("Read the tags of {Count} OneDrive song(s) for {User}; {Found} had MusicBrainz ids", songs.Count, userName, found);
    }

    /// <summary>The bytes of a file that hold its tags: its start, or more when the tags run past it.</summary>
    async Task<byte[]> ReadTagBytesAsync(string url, string extension, long fileSize, CancellationToken ct)
    {
        var head = await oauth.GetRangeAsync(url, TagReader.HeadBytes, ct);
        if (extension != ".m4a")
            return TagReader.NeededRange(extension, head) is { } range
                ? await oauth.GetRangeAsync(url, range.Offset, range.Length, ct)
                : head;

        // M4A: the tags are in the moov box, which often comes after the audio (mdat).
        var buffer = head;
        long offset = 0;
        for (int step = 0; step < 4; step++)
        {
            var next = TagReader.Mp4Step(buffer, offset, fileSize);
            if (next == null)
                return [];
            if (next.Value.MoovStart is { } start)
                return buffer[start..];
            if (step > 0 && next.Value.Offset == offset)
                return buffer; // A moov larger than MaxTagBytes: read what was fetched.
            offset = next.Value.Offset;
            buffer = await oauth.GetRangeAsync(url, offset, next.Value.Length, ct);
        }
        return [];
    }

    /// <summary>Marks WMA files under Windows Media DRM: their licenses came from servers that are gone.</summary>
    async Task CheckProtectionAsync(string userName, CancellationToken ct)
    {
        foreach (var song in await store.ListUncheckedWmaAsync(userName, 200))
        {
            try
            {
                string? url = await GetDownloadUrlAsync(userName, song.ItemId, ct);
                if (url == null)
                    continue;
                var head = await oauth.GetRangeAsync(url, 64 * 1024, ct);
                song.Protected = head.AsSpan().IndexOf(s_asfEncryption) >= 0 || head.AsSpan().IndexOf(s_asfExtEncryption) >= 0;
                song.ProtectionChecked = true;
                if (song.Protected)
                {
                    song.MatchState = OneDriveMatch.Skipped;
                    song.MatchedAt = DateTime.UtcNow;
                }
                await store.SaveItemAsync(song);
            }
            catch (Exception ex) when (ex is HttpRequestException or GraphException or OAuthException)
            {
                log.LogInformation(ex, "Couldn't check {Name} for DRM", song.Name);
            }
        }
    }

    /// <summary>Looks songs up on MusicBrainz, a few hundred per scan (MusicBrainz allows about one request a second).</summary>
    async Task MatchAsync(string userName, CancellationToken ct)
    {
        int pauses = 0;
        foreach (var song in await store.ListUnmatchedSongsAsync(userName, MatchesPerScan))
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    await matcher.MatchAsync(song, ct);
                    await store.SaveItemAsync(song);
                    break;
                }
                catch (MusicBrainzBusyException)
                {
                    // Rate limited: back off so the catalog's own lookups get through, then
                    // carry on. After a few busy spells the rest wait for the next scan.
                    if (++pauses > MaxBusyPauses)
                    {
                        log.LogInformation("MusicBrainz is still busy; the rest of {User}'s OneDrive songs wait for the next scan", userName);
                        return;
                    }
                    log.LogInformation("MusicBrainz is busy; pausing {User}'s OneDrive lookups for {Pause}", userName, MusicBrainzMatcher.BusyPause);
                    await Task.Delay(MusicBrainzMatcher.BusyPause, ct);
                }
            }
        }
    }

    /// <summary>
    /// A short-lived, pre-authenticated download URL for a file (Graph's
    /// <c>@microsoft.graph.downloadUrl</c>). Null if the file is gone or OneDrive isn't linked.
    /// </summary>
    public async Task<string?> GetDownloadUrlAsync(string userName, string itemId, CancellationToken ct = default)
    {
        var link = await links.GetFreshAsync(userName, Service, ct);
        if (link?.AccessToken == null)
            return null;
        var (status, json) = await oauth.GetJsonAsync(
            $"{Graph}/me/drive/items/{Uri.EscapeDataString(itemId)}?$select=id,@microsoft.graph.downloadUrl", link.AccessToken, ct: ct);
        if (status == 404)
            return null;
        if (status is < 200 or >= 300 || json is not { } j)
            throw new GraphException($"OneDrive answered HTTP {status} for a download link.");
        return ProviderCatalog.Str(j, "@microsoft.graph.downloadUrl");
    }
}

public sealed class GraphException(string message) : Exception(message);

/// <summary>Scans every linked OneDrive now and then, and when someone presses "Scan now".</summary>
public class OneDriveIndexService(IServiceProvider services, FederationStore links, IConfiguration config,
    ILogger<OneDriveIndexService> log) : BackgroundService
{
    static readonly TimeSpan Interval = TimeSpan.FromMinutes(30);
    readonly Channel<string> _requests = Channel.CreateUnbounded<string>();
    readonly HashSet<string> _queued = new();

    /// <summary>Queues a scan of one user's OneDrive (ignored if one is already waiting).</summary>
    public void Request(string userName)
    {
        lock (_queued)
            if (!_queued.Add(userName))
                return;
        _requests.Writer.TryWrite(userName);
    }

    public bool IsQueued(string userName)
    {
        lock (_queued)
            return _queued.Contains(userName);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Federation:OneDriveIndexing=off stops background scans (the tests scan by hand).
        if (string.Equals(config["Federation:OneDriveIndexing"], "off", StringComparison.OrdinalIgnoreCase))
            return;
        // Let the service start (and MongoDB come up) before the first pass.
        await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken);
        var nextFullPass = DateTime.UtcNow;
        while (!stoppingToken.IsCancellationRequested)
        {
            if (DateTime.UtcNow >= nextFullPass)
            {
                try
                {
                    foreach (var userName in await links.ListUsersLinkedToAsync(OneDriveIndexer.Service))
                        Request(userName);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    log.LogWarning(ex, "Couldn't list OneDrive links");
                }
                nextFullPass = DateTime.UtcNow + Interval;
            }

            using var wait = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            var untilNextPass = nextFullPass - DateTime.UtcNow;
            wait.CancelAfter(untilNextPass > TimeSpan.Zero ? untilNextPass : TimeSpan.Zero);
            string userToScan;
            try
            {
                userToScan = await _requests.Reader.ReadAsync(wait.Token);
            }
            catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
            {
                continue;
            }

            try
            {
                using var scope = services.CreateScope();
                var indexer = scope.ServiceProvider.GetRequiredService<OneDriveIndexer>();
                var result = await indexer.ScanAsync(userToScan, stoppingToken);
                log.LogInformation("OneDrive index for {User}: {Songs} songs ({Matched} identified), {Photos} pictures, {Videos} videos{Error}",
                    userToScan, result.Songs, result.Matched, result.Photos, result.Videos, result.Error == null ? "" : "; " + result.Error);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogWarning(ex, "OneDrive scan for {User} failed", userToScan);
            }
            finally
            {
                lock (_queued)
                    _queued.Remove(userToScan);
            }
        }
    }
}
