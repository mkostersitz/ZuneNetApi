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

        public Task ClearImagesAsync() => _imageCollection.DeleteManyAsync(_ => true);
    }
}

