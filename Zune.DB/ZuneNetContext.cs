using Microsoft.Extensions.Options;
using MongoDB.Driver;
using System;
using System.Collections.Generic;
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
        private readonly FieldProtector _protector;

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
            _protector = new FieldProtector(dbSettings.DataKey);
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
            if (entry?.SessionKey == null)
                return entry;

            bool legacy = !FieldProtector.IsProtected(entry.SessionKey);
            entry.SessionKey = _protector.Unprotect(entry.SessionKey, entry.TokenHash);
            // Encrypt session keys stored before encryption was turned on.
            if (legacy && _protector.Enabled)
                await SetStoredSessionKeyAsync(entry.TokenHash, entry.SessionKey);
            return entry;
        }

        /// <summary>Is <see cref="ZuneNetContextSettings.DataKey"/> set, so secrets are stored encrypted?</summary>
        public bool EncryptsSecrets => _protector.Enabled;

        /// <summary>Encrypts every session key that is still stored as plaintext.</summary>
        /// <returns>How many were encrypted.</returns>
        public async Task<int> ProtectStoredSessionKeysAsync()
        {
            if (!_protector.Enabled)
                return 0;
            var plain = Builders<TokenEntry>.Filter.And(
                Builders<TokenEntry>.Filter.Exists(e => e.SessionKey),
                Builders<TokenEntry>.Filter.Not(Builders<TokenEntry>.Filter.Regex(e => e.SessionKey, new MongoDB.Bson.BsonRegularExpression("^enc1:"))));
            int count = 0;
            foreach (var entry in await _authCollection.Find(plain).ToListAsync())
            {
                if (entry.SessionKey == null)
                    continue;
                await SetStoredSessionKeyAsync(entry.TokenHash, entry.SessionKey);
                count++;
            }
            return count;
        }

        Task SetStoredSessionKeyAsync(string tokenHash, string sessionKey) =>
            _authCollection.UpdateOneAsync(e => e.TokenHash == tokenHash,
                Builders<TokenEntry>.Update.Set(e => e.SessionKey, _protector.Protect(sessionKey, tokenHash)));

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
                new(tokenHash, normalizedUserName) { SessionKey = _protector.Protect(sessionKey, tokenHash) },
                new ReplaceOptions { IsUpsert = true });
        }

        public Task<LocalAccount?> GetLocalAccountAsync(string userName)
        {
            string normalized = NormalizeUserName(userName);
            return _accountCollection.Find(a => a.UserName == normalized).FirstOrDefaultAsync()!;
        }

        public Task UpsertLocalAccountAsync(LocalAccount account)
        {
            account.UserName = NormalizeUserName(account.UserName);
            return _accountCollection.ReplaceOneAsync(a => a.UserName == account.UserName, account,
                new ReplaceOptions { IsUpsert = true });
        }

        public Task<List<LocalAccount>> ListLocalAccountsAsync() =>
            _accountCollection.Find(_ => true).SortBy(a => a.UserName).ToListAsync();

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

        public Task ClearImagesAsync() => _imageCollection.DeleteManyAsync(_ => true);
    }
}

