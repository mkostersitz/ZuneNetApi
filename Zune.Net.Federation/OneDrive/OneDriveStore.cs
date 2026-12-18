using Microsoft.Extensions.Options;
using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;
using Zune.DB;
using Zune.DB.Models;

namespace Zune.Net.Federation.OneDrive;

/// <summary>Where one kind of a user's OneDrive (music, photos, videos) was last indexed from.</summary>
public class OneDriveIndexState
{
    /// <summary><c>{userName}|{kind}</c>.</summary>
    [BsonId]
    public string Id { get; set; } = null!;
    public string UserName { get; set; } = null!;
    public string Kind { get; set; } = null!;

    /// <summary>The drive item id of the indexed folder; a different one starts over.</summary>
    public string? FolderId { get; set; }
    public string? FolderName { get; set; }

    /// <summary>Graph's delta link: the next scan only reads what changed since.</summary>
    public string? DeltaLink { get; set; }

    public DateTime? LastScan { get; set; }
    public string? LastError { get; set; }
    public long Count { get; set; }

    public static string MakeId(string userName, string kind) => $"{userName}|{kind}";
}

/// <summary>MongoDB storage for indexed OneDrive files (shared with commerce and catalog) and scan state.</summary>
public class OneDriveStore
{
    readonly IMongoCollection<OneDriveItem> _items;
    readonly IMongoCollection<OneDriveIndexState> _states;

    public OneDriveStore(IOptions<ZuneNetContextSettings> settings)
        : this(new MongoClient(settings.Value.ConnectionString).GetDatabase(settings.Value.DatabaseName))
    {
    }

    public OneDriveStore(IMongoDatabase database)
    {
        _items = database.GetCollection<OneDriveItem>(ZuneNetContext.OneDriveCollectionName);
        _states = database.GetCollection<OneDriveIndexState>("OneDriveIndexState");
    }

    public async Task EnsureIndexesAsync()
    {
        await _items.Indexes.CreateOneAsync(new CreateIndexModel<OneDriveItem>(
            Builders<OneDriveItem>.IndexKeys.Ascending(i => i.MemberId).Ascending(i => i.Kind).Ascending(i => i.TitleKeys)));
        await _items.Indexes.CreateOneAsync(new CreateIndexModel<OneDriveItem>(
            Builders<OneDriveItem>.IndexKeys.Ascending(i => i.UserName).Ascending(i => i.Kind)));
        await _items.Indexes.CreateOneAsync(new CreateIndexModel<OneDriveItem>(
            Builders<OneDriveItem>.IndexKeys.Ascending(i => i.MemberId).Ascending(i => i.RecordingId)));
    }

    // ---- Items ----

    public async Task<OneDriveItem?> GetItemAsync(string userName, string itemId) =>
        await _items.Find(i => i.Id == OneDriveItem.MakeId(userName, itemId)).FirstOrDefaultAsync();

    public Task SaveItemAsync(OneDriveItem item) =>
        _items.ReplaceOneAsync(i => i.Id == item.Id, item, new ReplaceOptions { IsUpsert = true });

    public Task DeleteItemAsync(string userName, string itemId) =>
        _items.DeleteOneAsync(i => i.Id == OneDriveItem.MakeId(userName, itemId));

    public Task DeleteKindAsync(string userName, string kind) =>
        _items.DeleteManyAsync(i => i.UserName == userName && i.Kind == kind);

    public Task DeleteAllAsync(string userName) => Task.WhenAll(
        _items.DeleteManyAsync(i => i.UserName == userName),
        _states.DeleteManyAsync(s => s.UserName == userName));

    public Task<long> CountAsync(string userName, string kind) =>
        _items.CountDocumentsAsync(i => i.UserName == userName && i.Kind == kind);

    public Task<long> CountMatchedAsync(string userName) =>
        _items.CountDocumentsAsync(i => i.UserName == userName && i.Kind == OneDriveKind.Music && i.MatchState == OneDriveMatch.Matched);

    public Task<long> CountProtectedAsync(string userName) =>
        _items.CountDocumentsAsync(i => i.UserName == userName && i.Kind == OneDriveKind.Music && i.Protected);

    public Task<List<OneDriveItem>> ListFoldersAsync(string userName) =>
        _items.Find(i => i.UserName == userName && i.Kind == OneDriveKind.Folder).ToListAsync();

    /// <summary>Songs still missing an artist, album or title, to fill in from folder names.</summary>
    public Task<List<OneDriveItem>> ListUntaggedSongsAsync(string userName) =>
        _items.Find(i => i.UserName == userName && i.Kind == OneDriveKind.Music
            && (i.Artist == null || i.Album == null || i.Title == null)).ToListAsync();

    /// <summary>Songs whose files haven't been read for MusicBrainz ids (and, for WMA, DRM) yet.</summary>
    public Task<List<OneDriveItem>> ListSongsWithUnreadTagsAsync(string userName, int limit)
    {
        var f = Builders<OneDriveItem>.Filter;
        // Ne(true) also finds songs indexed before tags were read at all (no field).
        return _items.Find(f.Eq(i => i.UserName, userName) & f.Eq(i => i.Kind, OneDriveKind.Music)
                & f.Ne(i => i.TagsChecked, true))
            .Limit(limit).ToListAsync();
    }

    /// <summary>WMA files not yet checked for Windows Media DRM.</summary>
    public Task<List<OneDriveItem>> ListUncheckedWmaAsync(string userName, int limit)
    {
        var f = Builders<OneDriveItem>.Filter;
        return _items.Find(f.Eq(i => i.UserName, userName) & f.Eq(i => i.Kind, OneDriveKind.Music)
                & f.Eq(i => i.ProtectionChecked, false) & f.Regex(i => i.Name, new BsonRegularExpression(@"\.wma$", "i")))
            .Limit(limit).ToListAsync();
    }

    /// <summary>
    /// Songs to look up on MusicBrainz: never tried, or failed more than 6 hours ago. Only
    /// songs whose files were read first, so ids from their tags spare the search.
    /// </summary>
    public Task<List<OneDriveItem>> ListUnmatchedSongsAsync(string userName, int limit)
    {
        // Failed lookups (not "not found") are tried again after a while.
        var retryBefore = DateTime.UtcNow.AddHours(-6);
        return _items.Find(i => i.UserName == userName && i.Kind == OneDriveKind.Music && !i.Protected && i.TagsChecked
                && (i.MatchState == null || (i.MatchState == OneDriveMatch.Error && i.MatchedAt < retryBefore)))
            .Limit(limit).ToListAsync();
    }

    // ---- Scan state ----

    public async Task<OneDriveIndexState> GetStateAsync(string userName, string kind) =>
        await _states.Find(s => s.Id == OneDriveIndexState.MakeId(userName, kind)).FirstOrDefaultAsync()
        ?? new OneDriveIndexState { Id = OneDriveIndexState.MakeId(userName, kind), UserName = userName, Kind = kind };

    public Task<List<OneDriveIndexState>> ListStatesAsync(string userName) =>
        _states.Find(s => s.UserName == userName).ToListAsync();

    public Task SaveStateAsync(OneDriveIndexState state) =>
        _states.ReplaceOneAsync(s => s.Id == state.Id, state, new ReplaceOptions { IsUpsert = true });
}
