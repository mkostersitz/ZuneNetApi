using Microsoft.Extensions.Options;
using MongoDB.Driver;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading.Tasks;
using Zune.DB.Models;

namespace Zune.DB
{
    public class ZuneNetContext
    {
        private readonly IMongoCollection<Member> _memberCollection;
        private readonly IMongoCollection<TokenEntry> _authCollection;
        private readonly IMongoCollection<ImageEntry> _imageCollection;
        private readonly IMongoCollection<LocalAccount> _accountCollection;
        private readonly IMongoCollection<InboxMessage> _messageCollection;
        private readonly IMongoCollection<ProfileComment> _commentCollection;
        private readonly IMongoCollection<ProfileImage> _profileImageCollection;
        private readonly IMongoCollection<PlayRecord> _playCollection;
        private readonly IMongoCollection<FavoriteTrack> _favoriteCollection;
        private readonly IMongoCollection<OneDriveItem> _oneDriveCollection;
        private readonly FieldProtector? _protector;

        /// <summary>Whether sign-in secrets are encrypted before they are stored.</summary>
        public bool EncryptsSecrets => _protector != null;

        public ZuneNetContext(IOptions<ZuneNetContextSettings> dbSettings) : this(dbSettings.Value)
        {
        }

        public ZuneNetContext(ZuneNetContextSettings dbSettings)
        {
            if (dbSettings?.ConnectionString is null)
                throw new ZuneNetConfigurationException("MongoDB connection string was not provided.");

            if (dbSettings.DatabaseName is null)
                throw new ZuneNetConfigurationException("MongoDB database name was not provided.");
                
            var mongoClient = new MongoClient(dbSettings.ConnectionString);
            var mongoDatabase = mongoClient.GetDatabase(dbSettings.DatabaseName);

            _memberCollection = mongoDatabase.GetCollection<Member>(dbSettings.MemberCollectionName);
            _authCollection = mongoDatabase.GetCollection<TokenEntry>(dbSettings.AuthCollectionName);
            _imageCollection = mongoDatabase.GetCollection<ImageEntry>(dbSettings.ImageCollectionName);
            _accountCollection = mongoDatabase.GetCollection<LocalAccount>(dbSettings.AccountCollectionName ?? "LocalAccounts");
            _messageCollection = mongoDatabase.GetCollection<InboxMessage>(dbSettings.MessageCollectionName ?? "Messages");
            _commentCollection = mongoDatabase.GetCollection<ProfileComment>(dbSettings.CommentCollectionName ?? "Comments");
            _profileImageCollection = mongoDatabase.GetCollection<ProfileImage>("ProfileImages");
            _playCollection = mongoDatabase.GetCollection<PlayRecord>("Plays");
            _favoriteCollection = mongoDatabase.GetCollection<FavoriteTrack>("Favorites");
            _oneDriveCollection = mongoDatabase.GetCollection<OneDriveItem>(OneDriveCollectionName);
            _protector = FieldProtector.FromBase64(dbSettings.DataKey);
        }

        public async Task<List<Member>> GetAsync(Expression<Func<Member, bool>> filter = null) =>
            await _memberCollection.Find(filter ?? (_ => true)).ToListAsync();

        public async Task<Member?> GetSingleAsync(Expression<Func<Member, bool>> filter = null) =>
            await _memberCollection.Find(filter ?? (_ => true)).FirstOrDefaultAsync();

        public async Task<Member?> GetAsync(Guid id) =>
            await _memberCollection.Find(x => x.Id == id).FirstOrDefaultAsync();

        public Task<Member?> GetByIdOrZuneTag(string value)
        {
            // The client addresses members by their UserReadID (from the commerce sign-in
            // response) as well as by database id or Zune tag.
            return Guid.TryParse(value, out var id)
                ? GetSingleAsync(m => m.Id == id || m.UserReadID == id)
                : GetSingleAsync(m => m.ZuneTag == value);
        }

        /// <summary>
        /// Finds a member by Zune tag, ignoring case (people type tags by hand). The Zune
        /// software also lets people address messages and friend requests to a Windows Live
        /// ID email address, so a value with an @ also matches the member's account name.
        /// </summary>
        public Task<Member?> GetByZuneTagIgnoreCase(string zuneTag)
        {
            if (string.IsNullOrWhiteSpace(zuneTag))
                return Task.FromResult<Member?>(null);
            var exact = new MongoDB.Bson.BsonRegularExpression(
                $"^{System.Text.RegularExpressions.Regex.Escape(zuneTag.Trim())}$", "i");
            var filter = Builders<Member>.Filter.Regex(m => m.ZuneTag, exact);
            if (zuneTag.Contains('@'))
                filter |= Builders<Member>.Filter.Regex(m => m.UserName, exact);
            return _memberCollection.Find(filter).FirstOrDefaultAsync()!;
        }

        // ---- Social: friends and profile fields ----

        /// <summary>Makes two members friends of each other.</summary>
        public async Task AddFriendshipAsync(Guid a, Guid b)
        {
            if (a == b)
                return;
            await _memberCollection.UpdateOneAsync(m => m.Id == a, Builders<Member>.Update.AddToSet(m => m.Friends, b));
            await _memberCollection.UpdateOneAsync(m => m.Id == b, Builders<Member>.Update.AddToSet(m => m.Friends, a));
        }

        /// <summary>Ends a friendship in both directions.</summary>
        public async Task RemoveFriendshipAsync(Guid a, Guid b)
        {
            await _memberCollection.UpdateOneAsync(m => m.Id == a, Builders<Member>.Update.Pull(m => m.Friends, b));
            await _memberCollection.UpdateOneAsync(m => m.Id == b, Builders<Member>.Update.Pull(m => m.Friends, a));
        }

        /// <summary>Sets one profile text field (DisplayName, Status, Bio, Location).</summary>
        public Task SetProfileFieldAsync(Guid memberId, string fieldName, string value) =>
            _memberCollection.UpdateOneAsync(m => m.Id == memberId,
                Builders<Member>.Update.Set(fieldName, value).Set(m => m.Updated, DateTime.UtcNow));

        // ---- Inbox ----

        public Task AddMessageAsync(InboxMessage message) => _messageCollection.InsertOneAsync(message);

        public Task<List<InboxMessage>> GetInboxAsync(Guid recipientId) =>
            _messageCollection.Find(m => m.RecipientId == recipientId).SortByDescending(m => m.Received).ToListAsync();

        public Task<InboxMessage> GetMessageAsync(Guid id) =>
            _messageCollection.Find(m => m.Id == id).FirstOrDefaultAsync();

        public Task<long> CountUnreadAsync(Guid recipientId) =>
            _messageCollection.CountDocumentsAsync(m => m.RecipientId == recipientId && !m.IsRead);

        public Task MarkMessageReadAsync(Guid id) =>
            _messageCollection.UpdateOneAsync(m => m.Id == id, Builders<InboxMessage>.Update.Set(m => m.IsRead, true));

        public Task DeleteMessageAsync(Guid id) => _messageCollection.DeleteOneAsync(m => m.Id == id);

        // ---- Profile pictures and backgrounds ----

        public Task SetProfileImageAsync(ProfileImage image) =>
            _profileImageCollection.ReplaceOneAsync(i => i.Key == image.Key, image, new ReplaceOptions { IsUpsert = true });

        public Task<ProfileImage> GetProfileImageAsync(Guid memberId, string kind)
        {
            string key = ProfileImage.MakeKey(memberId, kind);
            return _profileImageCollection.Find(i => i.Key == key).FirstOrDefaultAsync();
        }

        // ---- Play history (usage reports) ----

        /// <summary>
        /// Stores the actions of one usage report and returns how many were new. Zune resends
        /// actions it has already reported, so actions already stored (same <see cref="PlayRecord.Key"/>)
        /// are skipped, and the member's play count is recounted from the stored plays.
        /// </summary>
        public async Task<int> AddPlaysAsync(Guid memberId, IReadOnlyCollection<PlayRecord> plays)
        {
            await RemoveRepeatedPlaysAsync(memberId);
            if (plays.Count == 0)
                return 0;

            foreach (var p in plays)
                p.Key ??= PlayRecord.MakeKey(memberId, p.ActionType, p.Fields);
            var incoming = plays.GroupBy(p => p.Key).Select(g => g.First()).ToList();
            var keys = incoming.Select(p => p.Key).ToList();
            var stored = (await _playCollection
                    .Find(Builders<PlayRecord>.Filter.Eq(p => p.MemberId, memberId) & Builders<PlayRecord>.Filter.In(p => p.Key, keys))
                    .Project(p => p.Key).ToListAsync())
                .ToHashSet();
            var fresh = incoming.Where(p => !stored.Contains(p.Key)).ToList();
            if (fresh.Count > 0)
                await _playCollection.InsertManyAsync(fresh);

            if (fresh.Any(p => p.ActionType == "trackPlay"))
                await RecountPlaysAsync(memberId);
            return fresh.Count;
        }

        /// <summary>
        /// Gives the member's stored actions that predate <see cref="PlayRecord.Key"/> their key and
        /// deletes the repeated copies (earliest received copy kept), then recounts plays.
        /// Does nothing once every stored action has a key.
        /// </summary>
        private async Task RemoveRepeatedPlaysAsync(Guid memberId)
        {
            var unkeyed = await _playCollection
                .Find(p => p.MemberId == memberId && p.Key == null)
                .SortBy(p => p.Received).ToListAsync();
            if (unkeyed.Count == 0)
                return;

            var seen = (await _playCollection
                    .Find(p => p.MemberId == memberId && p.Key != null)
                    .Project(p => p.Key).ToListAsync())
                .ToHashSet();
            var writes = new List<WriteModel<PlayRecord>>();
            foreach (var p in unkeyed)
            {
                string key = PlayRecord.MakeKey(memberId, p.ActionType, p.Fields);
                writes.Add(seen.Add(key)
                    ? new UpdateOneModel<PlayRecord>(Builders<PlayRecord>.Filter.Eq(x => x.Id, p.Id),
                        Builders<PlayRecord>.Update.Set(x => x.Key, key))
                    : new DeleteOneModel<PlayRecord>(Builders<PlayRecord>.Filter.Eq(x => x.Id, p.Id)));
            }
            await _playCollection.BulkWriteAsync(writes);
            await RecountPlaysAsync(memberId);
        }

        /// <summary>Sets the member's play count to the number of stored track plays.</summary>
        private async Task RecountPlaysAsync(Guid memberId)
        {
            long count = await _playCollection.CountDocumentsAsync(p => p.MemberId == memberId && p.ActionType == "trackPlay");
            await _memberCollection.UpdateOneAsync(m => m.Id == memberId,
                Builders<Member>.Update.Set(m => m.PlayCount, (int)count));
        }

        public Task<List<PlayRecord>> GetPlaysAsync(Guid memberId, int limit) =>
            _playCollection.Find(p => p.MemberId == memberId && p.ActionType == "trackPlay")
                .SortByDescending(p => p.Played).Limit(limit).ToListAsync();

        /// <summary>
        /// Fills in the song's title, artist and album on every stored play of it. Zune's
        /// usage reports carry only the song's id.
        /// </summary>
        public Task SetPlayDetailsAsync(Guid mediaId, string title, string artist, Guid artistId, string album, Guid albumId) =>
            _playCollection.UpdateManyAsync(p => p.MediaId == mediaId,
                Builders<PlayRecord>.Update
                    .Set(p => p.Title, title)
                    .Set(p => p.Artist, artist)
                    .Set(p => p.ArtistId, artistId)
                    .Set(p => p.Album, album)
                    .Set(p => p.AlbumId, albumId));

        // ---- Favorite songs (BuiltIn-FavoriteTracks) ----

        /// <summary>Adds the song, or moves it to the top if it is already a favorite.</summary>
        public Task AddFavoriteAsync(FavoriteTrack favorite)
        {
            favorite.Key = FavoriteTrack.MakeKey(favorite.MemberId, favorite.MediaId);
            return _favoriteCollection.ReplaceOneAsync(f => f.Key == favorite.Key, favorite,
                new ReplaceOptions { IsUpsert = true });
        }

        public Task RemoveFavoriteAsync(Guid memberId, Guid mediaId)
        {
            string key = FavoriteTrack.MakeKey(memberId, mediaId);
            return _favoriteCollection.DeleteOneAsync(f => f.Key == key);
        }

        /// <summary>The member's song ratings (trackRate usage actions), oldest first.</summary>
        public Task<List<PlayRecord>> GetRatingsAsync(Guid memberId) =>
            _playCollection.Find(p => p.MemberId == memberId && p.ActionType == "trackRate")
                .SortBy(p => p.Played).ToListAsync();

        public Task<List<FavoriteTrack>> GetFavoritesAsync(Guid memberId, int limit) =>
            _favoriteCollection.Find(f => f.MemberId == memberId)
                .SortByDescending(f => f.Added).Limit(limit).ToListAsync();

        public Task SetFavoriteDetailsAsync(Guid mediaId, string title, string artist, Guid artistId, string album, Guid albumId) =>
            _favoriteCollection.UpdateManyAsync(f => f.MediaId == mediaId,
                Builders<FavoriteTrack>.Update
                    .Set(f => f.Title, title)
                    .Set(f => f.Artist, artist)
                    .Set(f => f.ArtistId, artistId)
                    .Set(f => f.Album, album)
                    .Set(f => f.AlbumId, albumId));

        // ---- Profile comments ----

        public Task AddCommentAsync(ProfileComment comment) => _commentCollection.InsertOneAsync(comment);

        public Task<List<ProfileComment>> GetCommentsAsync(Guid profileId) =>
            _commentCollection.Find(c => c.ProfileId == profileId).SortByDescending(c => c.Posted).ToListAsync();

        public Task<ProfileComment> GetCommentAsync(Guid id) =>
            _commentCollection.Find(c => c.Id == id).FirstOrDefaultAsync();

        public Task DeleteCommentAsync(Guid id) => _commentCollection.DeleteOneAsync(c => c.Id == id);

        public async Task CreateAsync(Member newMember) =>
            await _memberCollection.InsertOneAsync(newMember);

        public async Task UpdateAsync(Guid id, Member updatedMember) =>
            await _memberCollection.ReplaceOneAsync(x => x.Id == id, updatedMember);

        public async Task RemoveAsync(Guid id) =>
            await _memberCollection.DeleteOneAsync(x => x.Id == id);

        public Task ClearMembersAsync() => _memberCollection.DeleteManyAsync(_ => true);

        public async Task<TokenEntry> GetCidByToken(string token)
        {
            string tokenHash = Helpers.Hash(NormalizeToken(token));
            var entry = await _authCollection.Find(e => e.TokenHash == tokenHash).FirstOrDefaultAsync();

            // Only the login service has the key and reads SessionKey. Elsewhere an
            // encrypted session key is dropped rather than handed out as if it were base64.
            if (entry?.SessionKey != null && FieldProtector.IsProtected(entry.SessionKey))
                entry.SessionKey = _protector?.Unprotect(entry.SessionKey, SessionKeyContext(entry.TokenHash));
            return entry;
        }

        static string SessionKeyContext(string tokenHash) => "Auth.SessionKey:" + tokenHash;
        static string AccountContext(string field, string userName) => $"LocalAccounts.{field}:{userName}";

        public async Task<Member> GetMemberByToken(string token)
        {
            var entry = await GetCidByToken(token);
            if (entry == null)
                return null;

            // Microsoft/Escargot may return the account name with different casing than
            // the one the member was created with, so compare case-insensitively.
            var userNameFilter = Builders<Member>.Filter.Regex(
                m => m.UserName,
                new MongoDB.Bson.BsonRegularExpression(
                    $"^{System.Text.RegularExpressions.Regex.Escape(entry.UserName)}$", "i"));
            return await _memberCollection.Find(userNameFilter).FirstOrDefaultAsync();
        }

        public static string NormalizeUserName(string userName) => userName.Trim().ToLowerInvariant();

        /// <summary>
        /// Reduces a Passport token to the part that identifies the session, so that the
        /// same token matches whether a client sends "t=...&amp;p=...", just "t=...", the
        /// bare ticket, or the value wrapped in quotes.
        /// </summary>
        public static string NormalizeToken(string token)
        {
            if (string.IsNullOrEmpty(token))
                return token;

            token = token.Trim().Trim('"');
            int tIdx = token.StartsWith("t=") ? 0 : token.IndexOf("&t=", StringComparison.Ordinal) + 1;
            if (tIdx >= 0 && token.Length > tIdx + 2 && token[tIdx] == 't' && token[tIdx + 1] == '=')
            {
                token = token[(tIdx + 2)..];
                int end = token.IndexOf('&');
                if (end >= 0)
                    token = token[..end];
            }
            return token;
        }

        public async Task AddToken(string token, string userName, string sessionKey = null)
        {
            string tokenHash = Helpers.Hash(NormalizeToken(token));
            string normalizedUserName = NormalizeUserName(userName);

            // TokenHash is the document _id, so upsert instead of insert to avoid a
            // duplicate-key exception when the same token is issued again.
            await _authCollection.ReplaceOneAsync(
                e => e.TokenHash == tokenHash,
                new(tokenHash, normalizedUserName)
                {
                    SessionKey = _protector != null ? _protector.Protect(sessionKey, SessionKeyContext(tokenHash)) : sessionKey,
                },
                new ReplaceOptions { IsUpsert = true });
        }

        public async Task<LocalAccount?> GetLocalAccountAsync(string userName)
        {
            string normalized = NormalizeUserName(userName);
            var stored = await _accountCollection.Find(a => a.UserName == normalized).FirstOrDefaultAsync();
            return stored == null ? null : Decrypt(stored);
        }

        public Task UpsertLocalAccountAsync(LocalAccount account)
        {
            account.UserName = NormalizeUserName(account.UserName);
            var stored = Encrypt(account);
            return _accountCollection.ReplaceOneAsync(a => a.UserName == account.UserName, stored,
                new ReplaceOptions { IsUpsert = true });
        }

        public async Task<List<LocalAccount>> ListLocalAccountsAsync()
        {
            var stored = await _accountCollection.Find(_ => true).SortBy(a => a.UserName).ToListAsync();
            return stored.ConvertAll(Decrypt);
        }

        /// <summary>
        /// Encrypts any sign-in secrets still stored in plaintext (accounts and DA session keys).
        /// Does nothing without a key.
        /// </summary>
        /// <returns>The number of accounts and tokens rewritten.</returns>
        public async Task<(int Accounts, int Tokens)> EncryptLegacySecretsAsync()
        {
            if (_protector == null)
                return (0, 0);

            int accounts = 0, tokens = 0;
            foreach (var account in await _accountCollection.Find(_ => true).ToListAsync())
            {
                if (FieldProtector.IsProtected(account.PasswordHash) && FieldProtector.IsProtected(account.PasswordSalt))
                    continue;
                await UpsertLocalAccountAsync(Decrypt(account));
                accounts++;
            }

            var legacyTokens = await _authCollection.Find(e => e.SessionKey != null && !e.SessionKey.StartsWith(FieldProtector.Prefix)).ToListAsync();
            foreach (var entry in legacyTokens)
            {
                entry.SessionKey = _protector.Protect(entry.SessionKey, SessionKeyContext(entry.TokenHash));
                await _authCollection.ReplaceOneAsync(e => e.TokenHash == entry.TokenHash, entry);
                tokens++;
            }
            return (accounts, tokens);
        }

        /// <summary>Counts stored sign-in secrets that are encrypted (to catch a missing key).</summary>
        public async Task<long> CountEncryptedSecretsAsync()
        {
            long accounts = await _accountCollection.CountDocumentsAsync(a => a.PasswordHash.StartsWith(FieldProtector.Prefix));
            long tokens = await _authCollection.CountDocumentsAsync(e => e.SessionKey != null && e.SessionKey.StartsWith(FieldProtector.Prefix));
            return accounts + tokens;
        }

        LocalAccount Encrypt(LocalAccount account)
        {
            if (_protector == null)
                return account;
            return new LocalAccount
            {
                UserName = account.UserName,
                PasswordHash = _protector.Protect(account.PasswordHash, AccountContext(nameof(LocalAccount.PasswordHash), account.UserName))!,
                PasswordSalt = _protector.Protect(account.PasswordSalt, AccountContext(nameof(LocalAccount.PasswordSalt), account.UserName))!,
                PasswordIterations = account.PasswordIterations,
                Cid = account.Cid,
                Puid = account.Puid,
            };
        }

        LocalAccount Decrypt(LocalAccount stored)
        {
            bool encrypted = FieldProtector.IsProtected(stored.PasswordHash) || FieldProtector.IsProtected(stored.PasswordSalt);
            if (!encrypted)
                return stored;
            if (_protector == null)
                throw new ZuneNetConfigurationException(
                    "Sign-in accounts are encrypted but this service has no key. Set ZuneNetContext__DataKey (ZUNE_DATA_KEY in .env).");

            stored.PasswordHash = _protector.Unprotect(stored.PasswordHash, AccountContext(nameof(LocalAccount.PasswordHash), stored.UserName))!;
            stored.PasswordSalt = _protector.Unprotect(stored.PasswordSalt, AccountContext(nameof(LocalAccount.PasswordSalt), stored.UserName))!;
            return stored;
        }

        public Task ClearTokensAsync() => _authCollection.DeleteManyAsync(_ => true);

        public Task<ImageEntry> GetImageEntryAsync(Guid id) =>
            _imageCollection.Find(x => x.Id == id).FirstOrDefaultAsync();

        public async Task<ImageEntry> AddImageAsync(string url)
        {
            ImageEntry entry = new(Helpers.GenerateGuid(url), url);

            if (await GetImageEntryAsync(entry.Id) == null)
            {
                await _imageCollection.InsertOneAsync(entry);
            }
            else
            {
                var update = Builders<ImageEntry>.Update.Set(nameof(ImageEntry.Url), url);
                await _imageCollection.UpdateOneAsync(e => e.Id == entry.Id, update);
            }

            return entry;
        }

        // ---- Linked OneDrive libraries (written by Zune.Net.Federation) ----

        public const string OneDriveCollectionName = "OneDriveItems";

        /// <summary>
        /// Songs in a member's linked OneDrive filed under any of these title keys
        /// (<see cref="SongMatcher.TitleKeys"/>), leaving out DRM-protected files.
        /// </summary>
        public Task<List<OneDriveItem>> FindOneDriveSongsAsync(Guid memberId, IEnumerable<string> titleKeys)
        {
            var keys = titleKeys.Where(k => k.Length > 0).Distinct().ToList();
            if (keys.Count == 0)
                return Task.FromResult(new List<OneDriveItem>());
            var filter = Builders<OneDriveItem>.Filter.Eq(i => i.MemberId, memberId)
                & Builders<OneDriveItem>.Filter.Eq(i => i.Kind, OneDriveKind.Music)
                & Builders<OneDriveItem>.Filter.Ne(i => i.Protected, true)
                & Builders<OneDriveItem>.Filter.AnyIn(i => i.TitleKeys, keys);
            return _oneDriveCollection.Find(filter).ToListAsync();
        }

        /// <summary>
        /// The member's OneDrive song (if any) for a catalog song, matched by artist and title
        /// the same way as the server's own music folder.
        /// </summary>
        public async Task<OneDriveItem?> FindOneDriveSongAsync(Guid memberId, string? artist, string? title, string? album, TimeSpan duration)
        {
            var candidates = await FindOneDriveSongsAsync(memberId, SongMatcher.TitleKeys(title));
            return SongMatcher.Pick(candidates, artist, title, album, duration);
        }

        /// <summary>Songs in the member's OneDrive that MusicBrainz identified, for purchase history.</summary>
        public Task<List<OneDriveItem>> ListMatchedOneDriveSongsAsync(Guid memberId) =>
            _oneDriveCollection.Find(i => i.MemberId == memberId && i.Kind == OneDriveKind.Music
                && i.MatchState == OneDriveMatch.Matched && i.RecordingId != null && i.Protected != true)
                .ToListAsync();

        /// <summary>Whether the member's OneDrive has a song MusicBrainz identified as this recording.</summary>
        public async Task<OneDriveItem?> GetOneDriveSongByRecordingAsync(Guid memberId, Guid recordingId) =>
            await _oneDriveCollection.Find(i => i.MemberId == memberId && i.Kind == OneDriveKind.Music
                && i.RecordingId == recordingId && i.Protected != true).FirstOrDefaultAsync();

        public Task ClearImagesAsync() => _imageCollection.DeleteManyAsync(_ => true);
    }
}

