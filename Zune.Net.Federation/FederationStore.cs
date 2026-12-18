using Microsoft.Extensions.Options;
using MongoDB.Driver;
using Zune.DB;

namespace Zune.Net.Federation;

/// <summary>
/// MongoDB storage for linked accounts, OAuth sign-ins in progress, subscriptions and
/// pending purchases. Access and refresh tokens are encrypted with the server's data key
/// (<c>ZUNE_DATA_KEY</c>), each bound to its own document and field.
/// </summary>
public class FederationStore
{
    public static readonly TimeSpan StateLifetime = TimeSpan.FromMinutes(15);

    private readonly IMongoCollection<LinkedAccount> _links;
    private readonly IMongoCollection<OAuthState> _states;
    private readonly IMongoCollection<SubscriptionSet> _subscriptions;
    private readonly IMongoCollection<PendingPurchase> _purchases;
    private readonly FieldProtector? _protector;

    public FederationStore(IOptions<ZuneNetContextSettings> settings)
        : this(new MongoClient(settings.Value.ConnectionString).GetDatabase(settings.Value.DatabaseName),
               FieldProtector.FromBase64(settings.Value.DataKey))
    {
    }

    public FederationStore(IMongoDatabase database, FieldProtector? protector)
    {
        _links = database.GetCollection<LinkedAccount>("LinkedAccounts");
        _states = database.GetCollection<OAuthState>("FederationOAuthStates");
        _subscriptions = database.GetCollection<SubscriptionSet>("FederationSubscriptions");
        _purchases = database.GetCollection<PendingPurchase>("PendingPurchases");
        _protector = protector;
    }

    /// <summary>Tokens are only stored when they can be encrypted.</summary>
    public bool CanStoreTokens => _protector != null;

    public async Task EnsureIndexesAsync()
    {
        await _states.Indexes.CreateOneAsync(new CreateIndexModel<OAuthState>(
            Builders<OAuthState>.IndexKeys.Ascending(s => s.Created),
            new CreateIndexOptions { ExpireAfter = StateLifetime }));
        await _links.Indexes.CreateOneAsync(new CreateIndexModel<LinkedAccount>(
            Builders<LinkedAccount>.IndexKeys.Ascending(l => l.UserName)));
        await _purchases.Indexes.CreateOneAsync(new CreateIndexModel<PendingPurchase>(
            Builders<PendingPurchase>.IndexKeys.Ascending(p => p.UserName).Descending(p => p.Created)));
    }

    // ---- Linked accounts ----

    static string TokenContext(string field, string id) => $"LinkedAccounts.{field}:{id}";

    /// <summary>Reads a link with its tokens decrypted.</summary>
    public async Task<LinkedAccount?> GetLinkAsync(string userName, string service)
    {
        var stored = await _links.Find(l => l.Id == LinkedAccount.MakeId(userName, service)).FirstOrDefaultAsync();
        return stored == null ? null : Decrypt(stored);
    }

    /// <summary>Lists a user's links without their tokens.</summary>
    public async Task<List<LinkedAccount>> ListLinksAsync(string userName)
    {
        var links = await _links.Find(l => l.UserName == userName).ToListAsync();
        foreach (var link in links)
            link.AccessToken = link.RefreshToken = null;
        return links;
    }

    /// <summary>Links whose access token expires before <paramref name="before"/> and can be refreshed.</summary>
    public async Task<List<LinkedAccount>> ListExpiringAsync(DateTime before)
    {
        var stored = await _links.Find(l => l.Status == LinkStatus.Linked && l.RefreshToken != null
            && l.ExpiresAt != null && l.ExpiresAt < before).ToListAsync();
        return stored.ConvertAll(Decrypt);
    }

    /// <summary>Zune accounts with a working link to <paramref name="service"/>.</summary>
    public async Task<List<string>> ListUsersLinkedToAsync(string service) =>
        await _links.Find(l => l.Service == service && l.Status == LinkStatus.Linked)
            .Project(l => l.UserName).ToListAsync();

    public Task SaveLinkAsync(LinkedAccount link)
    {
        if (_protector == null)
            throw new InvalidOperationException("ZUNE_DATA_KEY is not set, so tokens can't be stored encrypted.");
        link.Id = LinkedAccount.MakeId(link.UserName, link.Service);
        var stored = new LinkedAccount
        {
            Id = link.Id,
            UserName = link.UserName,
            MemberId = link.MemberId,
            Service = link.Service,
            ExternalUserId = link.ExternalUserId,
            DisplayName = link.DisplayName,
            Scopes = link.Scopes,
            AccessToken = _protector.Protect(link.AccessToken, TokenContext(nameof(LinkedAccount.AccessToken), link.Id)),
            RefreshToken = _protector.Protect(link.RefreshToken, TokenContext(nameof(LinkedAccount.RefreshToken), link.Id)),
            ExpiresAt = link.ExpiresAt,
            LinkedAt = link.LinkedAt,
            LastRefresh = link.LastRefresh,
            Status = link.Status,
            LastError = link.LastError,
            LastTestResult = link.LastTestResult,
            LastTestAt = link.LastTestAt,
            Options = link.Options,
        };
        return _links.ReplaceOneAsync(l => l.Id == stored.Id, stored, new ReplaceOptions { IsUpsert = true });
    }

    public Task SetTestResultAsync(string userName, string service, string result) =>
        _links.UpdateOneAsync(l => l.Id == LinkedAccount.MakeId(userName, service),
            Builders<LinkedAccount>.Update.Set(l => l.LastTestResult, result).Set(l => l.LastTestAt, DateTime.UtcNow));

    public Task SetOptionAsync(string userName, string service, string key, string value) =>
        _links.UpdateOneAsync(l => l.Id == LinkedAccount.MakeId(userName, service),
            value.Length == 0
                ? Builders<LinkedAccount>.Update.Unset("Options." + key)
                : Builders<LinkedAccount>.Update.Set("Options." + key, value));

    public Task MarkNeedsRelinkAsync(string id, string error) =>
        _links.UpdateOneAsync(l => l.Id == id,
            Builders<LinkedAccount>.Update.Set(l => l.Status, LinkStatus.NeedsRelink).Set(l => l.LastError, error));

    public async Task<bool> DeleteLinkAsync(string userName, string service) =>
        (await _links.DeleteOneAsync(l => l.Id == LinkedAccount.MakeId(userName, service))).DeletedCount > 0;

    LinkedAccount Decrypt(LinkedAccount stored)
    {
        if (_protector != null)
        {
            stored.AccessToken = _protector.Unprotect(stored.AccessToken, TokenContext(nameof(LinkedAccount.AccessToken), stored.Id));
            stored.RefreshToken = _protector.Unprotect(stored.RefreshToken, TokenContext(nameof(LinkedAccount.RefreshToken), stored.Id));
        }
        else if (FieldProtector.IsProtected(stored.AccessToken) || FieldProtector.IsProtected(stored.RefreshToken))
        {
            // Without the key the tokens are unreadable; never hand out ciphertext as a token.
            stored.AccessToken = stored.RefreshToken = null;
        }
        return stored;
    }

    // ---- OAuth state ----

    public Task AddStateAsync(OAuthState state) => _states.InsertOneAsync(state);

    /// <summary>Returns the sign-in in progress for <paramref name="state"/> once, then forgets it.</summary>
    public async Task<OAuthState?> TakeStateAsync(string state)
    {
        var found = await _states.FindOneAndDeleteAsync(s => s.State == state);
        return found != null && found.Created > DateTime.UtcNow - StateLifetime ? found : null;
    }

    // ---- Subscriptions ----

    public async Task<List<string>> GetSubscriptionsAsync(string userName) =>
        (await _subscriptions.Find(s => s.UserName == userName).FirstOrDefaultAsync())?.Services ?? new();

    public Task SetSubscriptionsAsync(string userName, IEnumerable<string> services) =>
        _subscriptions.ReplaceOneAsync(s => s.UserName == userName,
            new SubscriptionSet { UserName = userName, Services = services.Distinct().ToList(), Updated = DateTime.UtcNow },
            new ReplaceOptions { IsUpsert = true });

    // ---- Pending purchases ----

    public Task AddPurchaseAsync(PendingPurchase purchase) => _purchases.InsertOneAsync(purchase);

    public Task<List<PendingPurchase>> ListPurchasesAsync(string userName, int limit = 50) =>
        _purchases.Find(p => p.UserName == userName).SortByDescending(p => p.Created).Limit(limit).ToListAsync();

    /// <returns>false if the purchase doesn't exist, isn't the user's, or is already resolved.</returns>
    public async Task<bool> ResolvePurchaseAsync(string userName, Guid id, string status)
    {
        var result = await _purchases.UpdateOneAsync(
            p => p.Id == id && p.UserName == userName && p.Status == PurchaseStatus.Pending,
            Builders<PendingPurchase>.Update.Set(p => p.Status, status).Set(p => p.Resolved, DateTime.UtcNow));
        return result.ModifiedCount > 0;
    }
}
