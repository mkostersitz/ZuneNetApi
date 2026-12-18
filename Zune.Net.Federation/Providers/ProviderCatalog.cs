using System.Text.Json;

namespace Zune.Net.Federation.Providers;

/// <summary>How a provider's token endpoint expects the client credentials.</summary>
public enum ClientAuth { Body, Basic }

/// <summary>A service linked through OAuth 2.0 authorization code + PKCE.</summary>
public sealed record OAuthProvider
{
    public required string Key { get; init; }
    public required string Name { get; init; }

    /// <summary>What Zune gets from it, for the page.</summary>
    public required string Media { get; init; }

    public required string AuthorizeUrl { get; init; }
    public required string TokenUrl { get; init; }
    public required string DefaultScopes { get; init; }
    public ClientAuth ClientAuth { get; init; } = ClientAuth.Body;
    public IReadOnlyDictionary<string, string> ExtraAuthorizeParams { get; init; } = new Dictionary<string, string>();

    /// <summary>Endpoint that revokes a token (RFC 7009 style, <c>token=</c>), if the provider has one.</summary>
    public string? RevokeUrl { get; init; }

    /// <summary>Where the user removes the app's access themselves.</summary>
    public required string ManageAccessUrl { get; init; }

    /// <summary>Where the server operator registers the app.</summary>
    public required string ConsoleUrl { get; init; }

    public required string ProfileUrl { get; init; }

    /// <summary>Reads the provider's user id and display name from <see cref="ProfileUrl"/>.</summary>
    public required Func<JsonElement, (string? Id, string? Name)> ReadProfile { get; init; }

    /// <summary>A cheap read that proves the token works and reaches the user's media.</summary>
    public required string TestUrl { get; init; }
    public required Func<JsonElement, string> DescribeTest { get; init; }

    /// <summary>Shown under the service on the page.</summary>
    public string? Notes { get; init; }
}

/// <summary>A service with no sign-in for outside apps: the user just says they have it.</summary>
public sealed record SubscriptionService(string Key, string Name, string Media, string Notes);

public static class ProviderCatalog
{
    public const string AppleMusicKey = "applemusic";

    public static readonly IReadOnlyList<OAuthProvider> OAuth = new[]
    {
        new OAuthProvider
        {
            Key = "onedrive",
            Name = "OneDrive",
            Media = "Music, Video, Pictures",
            // "consumers": personal Microsoft accounts, which have the Music special folder.
            AuthorizeUrl = "https://login.microsoftonline.com/consumers/oauth2/v2.0/authorize",
            TokenUrl = "https://login.microsoftonline.com/consumers/oauth2/v2.0/token",
            DefaultScopes = "offline_access User.Read Files.Read",
            // select_account: always show the account picker, so the browser's signed-in
            // Microsoft account isn't used silently when the music lives on another one.
            ExtraAuthorizeParams = new Dictionary<string, string> { ["response_mode"] = "query", ["prompt"] = "select_account" },
            ManageAccessUrl = "https://account.live.com/consent/Manage",
            ConsoleUrl = "https://entra.microsoft.com/#view/Microsoft_AAD_RegisteredApps/ApplicationsListBlade",
            ProfileUrl = "https://graph.microsoft.com/v1.0/me",
            // Show the sign-in address: two Microsoft accounts often share a display name.
            ReadProfile = j => (Str(j, "id"), Str(j, "userPrincipalName") ?? Str(j, "mail") ?? Str(j, "displayName")),
            // The Music special folder follows the folder even if it is renamed or moved, so
            // the test names where it actually is and what is in it.
            TestUrl = "https://graph.microsoft.com/v1.0/me/drive/special/music?$expand=children($select=name)",
            DescribeTest = DescribeOneDriveMusic,
        },
        new OAuthProvider
        {
            Key = "spotify",
            Name = "Spotify",
            Media = "Music (saved songs, playlists)",
            AuthorizeUrl = "https://accounts.spotify.com/authorize",
            TokenUrl = "https://accounts.spotify.com/api/token",
            DefaultScopes = "user-library-read playlist-read-private user-read-private",
            ClientAuth = ClientAuth.Basic,
            // show_dialog: ask again (with a "Not you?" link) even if the browser already approved the app.
            ExtraAuthorizeParams = new Dictionary<string, string> { ["show_dialog"] = "true" },
            ManageAccessUrl = "https://www.spotify.com/account/apps/",
            ConsoleUrl = "https://developer.spotify.com/dashboard",
            ProfileUrl = "https://api.spotify.com/v1/me",
            ReadProfile = j => (Str(j, "id"), Str(j, "display_name")),
            TestUrl = "https://api.spotify.com/v1/me/tracks?limit=1",
            DescribeTest = j => $"{Int(j, "total")} saved song(s).",
            Notes = "Development-mode apps need a Premium account on the app owner and allow 5 users. Spotify never sends audio; songs play from your own files or a preview.",
        },
        new OAuthProvider
        {
            Key = "youtube",
            Name = "YouTube",
            Media = "Playlists, liked videos, subscriptions",
            AuthorizeUrl = "https://accounts.google.com/o/oauth2/v2/auth",
            TokenUrl = "https://oauth2.googleapis.com/token",
            DefaultScopes = "https://www.googleapis.com/auth/youtube.readonly",
            // offline + consent: Google only returns a refresh token on a fresh consent;
            // select_account shows the account picker.
            ExtraAuthorizeParams = new Dictionary<string, string> { ["access_type"] = "offline", ["prompt"] = "select_account consent" },
            RevokeUrl = "https://oauth2.googleapis.com/revoke",
            ManageAccessUrl = "https://myaccount.google.com/connections",
            ConsoleUrl = "https://console.cloud.google.com/apis/credentials",
            ProfileUrl = "https://www.googleapis.com/youtube/v3/channels?part=snippet&mine=true",
            ReadProfile = j => j.TryGetProperty("items", out var items) && items.GetArrayLength() > 0
                ? (Str(items[0], "id"), items[0].TryGetProperty("snippet", out var s) ? Str(s, "title") : null)
                : (null, null),
            TestUrl = "https://www.googleapis.com/youtube/v3/playlists?part=id&mine=true&maxResults=1",
            DescribeTest = j => j.TryGetProperty("pageInfo", out var p) ? $"{Int(p, "totalResults")} playlist(s)." : "Playlists readable.",
            Notes = "YouTube's policies allow lists only: videos open in the browser, never download into Zune.",
        },
        new OAuthProvider
        {
            Key = "amazonmusic",
            Name = "Amazon Music",
            Media = "Music (library, playlists)",
            AuthorizeUrl = "https://www.amazon.com/ap/oa",
            TokenUrl = "https://api.amazon.com/auth/o2/token",
            DefaultScopes = "profile",
            ManageAccessUrl = "https://www.amazon.com/ap/adam",
            ConsoleUrl = "https://developer.amazon.com/settings/console/securityprofile/overview.html",
            ProfileUrl = "https://api.amazon.com/user/profile",
            ReadProfile = j => (Str(j, "user_id"), Str(j, "name")),
            TestUrl = "https://api.amazon.com/user/profile",
            DescribeTest = j => $"Signed in as {Str(j, "name") ?? "an Amazon account"}. Music library access needs Amazon's closed-beta approval.",
            Notes = "The Amazon Music Web API is a closed beta. Linking proves Login with Amazon works; the library needs Amazon to approve the security profile.",
        },
    };

    public static readonly IReadOnlyList<SubscriptionService> Subscriptions = new[]
    {
        new SubscriptionService("icloud", "iCloud Drive and Photos", "Music, Video, Pictures",
            "No public API. Install iCloud for Windows on the Zune PC and sync the folders you want; Zune picks them up there."),
        new SubscriptionService("appletv", "Apple TV", "TV, Movies, Trailers", "Shows what you can watch or buy on Apple TV."),
        new SubscriptionService("primevideo", "Amazon Prime Video", "TV, Movies, Trailers", "Shows what's included with Prime, or to rent or buy."),
        new SubscriptionService("moviesanywhere", "Movies Anywhere", "Movies", "No user API: mark titles you own yourself."),
        new SubscriptionService("disneyplus", "Disney+", "TV, Movies", "Shows what's included with Disney+."),
        new SubscriptionService("hulu", "Hulu", "TV, Movies", "Shows what's included with Hulu."),
        new SubscriptionService("espn", "ESPN", "Sports shows", "Live sports aren't listed; shows and films only."),
    };

    public static OAuthProvider? FindOAuth(string key) =>
        OAuth.FirstOrDefault(p => string.Equals(p.Key, key, StringComparison.OrdinalIgnoreCase));

    public static bool IsSubscription(string key) =>
        Subscriptions.Any(s => string.Equals(s.Key, key, StringComparison.OrdinalIgnoreCase));

    /// <summary>Display name for any service key.</summary>
    public static string NameOf(string key) =>
        FindOAuth(key)?.Name
        ?? Subscriptions.FirstOrDefault(s => s.Key == key)?.Name
        ?? (key == AppleMusicKey ? "Apple Music" : key);

    internal static string DescribeOneDriveMusic(JsonElement j)
    {
        string name = Str(j, "name") ?? "Music";
        string? parent = j.TryGetProperty("parentReference", out var p) ? Str(p, "path") : null;
        // parentReference.path looks like "/drive/root:" or "/drive/root:/Some folder".
        string where = parent is { } path && path.IndexOf("root:", StringComparison.Ordinal) is int i and >= 0
            ? path[(i + 5)..].TrimEnd('/') + "/" + name
            : name;
        if (!where.StartsWith('/'))
            where = "/" + where;

        var names = new List<string>();
        if (j.TryGetProperty("children", out var children) && children.ValueKind == JsonValueKind.Array)
            foreach (var child in children.EnumerateArray())
                if (Str(child, "name") is { } n)
                    names.Add(n);
        long count = j.TryGetProperty("folder", out var f) ? Int(f, "childCount") : names.Count;

        string text = $"Music folder is {where} with {count} item(s)";
        if (names.Count > 0)
            text += ": " + string.Join(", ", names.Take(5)) + (names.Count > 5 ? ", ..." : "");
        if (j.TryGetProperty("deleted", out _))
            text += ". It is in the recycle bin";
        return text + ".";
    }

    internal static string? Str(JsonElement j, string name) =>
        j.ValueKind == JsonValueKind.Object && j.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    internal static long Int(JsonElement j, string name) =>
        j.ValueKind == JsonValueKind.Object && j.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt64() : 0;
}
