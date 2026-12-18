using MongoDB.Bson.Serialization.Attributes;

namespace Zune.Net.Federation;

public static class LinkStatus
{
    public const string Linked = "linked";
    public const string NeedsRelink = "needs-relink";
}

/// <summary>
/// One service linked to one Zune account. Tokens are stored encrypted
/// (<see cref="Zune.DB.FieldProtector"/>, bound to this document's id).
/// </summary>
public class LinkedAccount
{
    /// <summary><c>{userName}|{service}</c>.</summary>
    [BsonId]
    public string Id { get; set; } = null!;

    /// <summary>Zune sign-in name, normalized (lower case).</summary>
    public string UserName { get; set; } = null!;

    /// <summary>The Zune member this link belongs to.</summary>
    public Guid MemberId { get; set; }

    public string Service { get; set; } = null!;
    public string? ExternalUserId { get; set; }
    public string? DisplayName { get; set; }
    public string? Scopes { get; set; }

    /// <summary>Encrypted access token (or Apple Music User Token).</summary>
    public string? AccessToken { get; set; }

    /// <summary>Encrypted refresh token, if the provider issues one.</summary>
    public string? RefreshToken { get; set; }

    /// <summary>When the access token expires; null if the provider doesn't say.</summary>
    public DateTime? ExpiresAt { get; set; }

    public DateTime LinkedAt { get; set; }
    public DateTime? LastRefresh { get; set; }
    public string Status { get; set; } = LinkStatus.Linked;
    public string? LastError { get; set; }

    /// <summary>Result of the last "Test" press, shown on the page.</summary>
    public string? LastTestResult { get; set; }
    public DateTime? LastTestAt { get; set; }

    /// <summary>Per-service settings (folders to scan, playlists to import...).</summary>
    public Dictionary<string, string> Options { get; set; } = new();

    public static string MakeId(string userName, string service) => $"{userName}|{service}";
}

/// <summary>An OAuth sign-in in progress: binds the <c>state</c> value to a Zune account.</summary>
public class OAuthState
{
    [BsonId]
    public string State { get; set; } = null!;
    public string UserName { get; set; } = null!;
    public string Service { get; set; } = null!;
    public string CodeVerifier { get; set; } = null!;
    public string RedirectUri { get; set; } = null!;
    public DateTime Created { get; set; }
}

/// <summary>Services a Zune account has said it subscribes to (ones with no sign-in to link).</summary>
public class SubscriptionSet
{
    [BsonId]
    public string UserName { get; set; } = null!;
    public List<string> Services { get; set; } = new();
    public DateTime Updated { get; set; }
}

public static class PurchaseStatus
{
    public const string Pending = "pending";
    public const string Bought = "bought";
    public const string Cancelled = "cancelled";
}

/// <summary>
/// A purchase started in Zune that has to be finished on the service's own site
/// (spec: redirect-and-return).
/// </summary>
public class PendingPurchase
{
    [BsonId]
    public Guid Id { get; set; }
    public string UserName { get; set; } = null!;
    public string Service { get; set; } = null!;
    public string Title { get; set; } = null!;

    /// <summary>buy or rent.</summary>
    public string Offer { get; set; } = "buy";

    public string? PriceText { get; set; }

    /// <summary>The service's page for the title (http or https only).</summary>
    public string StoreUrl { get; set; } = null!;

    /// <summary>music, movie, tv, musicvideo...</summary>
    public string? MediaType { get; set; }

    /// <summary>Who added it: zune-client, test, api.</summary>
    public string Source { get; set; } = "api";

    public string Status { get; set; } = PurchaseStatus.Pending;
    public DateTime Created { get; set; }
    public DateTime? Resolved { get; set; }
}
