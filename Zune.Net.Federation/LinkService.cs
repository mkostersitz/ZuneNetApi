using System.Text.Json;
using Zune.Net.Federation.Providers;

namespace Zune.Net.Federation;

/// <summary>Links, tests, refreshes and unlinks services for a Zune account.</summary>
public class LinkService(FederationStore store, OAuthClient oauth, AppleMusicTokens apple, Music.OneDriveMusicStore music,
    ILogger<LinkService> log)
{
    /// <summary>Refresh this long before the access token runs out.</summary>
    public static readonly TimeSpan RefreshMargin = TimeSpan.FromMinutes(10);

    public static string RedirectUri(string baseUrl, OAuthProvider provider) =>
        $"{baseUrl.TrimEnd('/')}/link/{provider.Key}/callback";

    /// <summary>Starts an OAuth sign-in; returns the provider URL to send the browser to.</summary>
    public async Task<string> StartAsync(OAuthProvider provider, string userName, string baseUrl)
    {
        var state = new OAuthState
        {
            State = Pkce.NewState(),
            UserName = userName,
            Service = provider.Key,
            CodeVerifier = Pkce.NewVerifier(),
            RedirectUri = RedirectUri(baseUrl, provider),
            Created = DateTime.UtcNow,
        };
        await store.AddStateAsync(state);
        return oauth.BuildAuthorizeUrl(provider, state.RedirectUri, state.State, state.CodeVerifier);
    }

    /// <summary>
    /// Finishes an OAuth sign-in. The state must belong to the signed-in Zune account, so a
    /// link started by someone else can't be completed in this browser.
    /// </summary>
    public async Task<LinkedAccount> CompleteAsync(OAuthProvider provider, string userName, Guid memberId, string state, string code)
    {
        var pending = await store.TakeStateAsync(state);
        if (pending == null || pending.UserName != userName || pending.Service != provider.Key)
            throw new OAuthException("invalid_state", "This sign-in expired or was started from another account. Try linking again.");

        var tokens = await oauth.ExchangeCodeAsync(provider, code, pending.RedirectUri, pending.CodeVerifier);
        var link = new LinkedAccount
        {
            UserName = userName,
            MemberId = memberId,
            Service = provider.Key,
            AccessToken = tokens.AccessToken,
            RefreshToken = tokens.RefreshToken,
            ExpiresAt = tokens.ExpiresAt,
            Scopes = tokens.Scope ?? oauth.ScopesFor(provider),
            LinkedAt = DateTime.UtcNow,
            Status = LinkStatus.Linked,
        };

        try
        {
            var (status, json) = await oauth.GetJsonAsync(provider.ProfileUrl, tokens.AccessToken);
            if (status is >= 200 and < 300 && json is { } profile)
                (link.ExternalUserId, link.DisplayName) = provider.ReadProfile(profile);
            else
                log.LogWarning("{Provider} profile read returned HTTP {Status}", provider.Key, status);
        }
        catch (HttpRequestException ex)
        {
            log.LogWarning(ex, "{Provider} profile read failed", provider.Key);
        }

        await store.SaveLinkAsync(link);
        return link;
    }

    /// <summary>Stores the Music User Token MusicKit on the Web handed to the page.</summary>
    public async Task<LinkedAccount> LinkAppleMusicAsync(string userName, Guid memberId, string musicUserToken)
    {
        var link = new LinkedAccount
        {
            UserName = userName,
            MemberId = memberId,
            Service = ProviderCatalog.AppleMusicKey,
            AccessToken = musicUserToken,
            LinkedAt = DateTime.UtcNow,
            Status = LinkStatus.Linked,
        };
        try
        {
            var (status, json) = await AppleGetAsync("/v1/me/storefront", musicUserToken);
            if (status is >= 200 and < 300 && json is { } j && j.TryGetProperty("data", out var data) && data.GetArrayLength() > 0)
            {
                link.ExternalUserId = ProviderCatalog.Str(data[0], "id");
                link.DisplayName = data[0].TryGetProperty("attributes", out var a) ? ProviderCatalog.Str(a, "name") : null;
                link.Options["storefront"] = link.ExternalUserId ?? "us";
            }
        }
        catch (HttpRequestException ex)
        {
            log.LogWarning(ex, "Apple Music storefront read failed");
        }
        await store.SaveLinkAsync(link);
        return link;
    }

    /// <summary>
    /// Returns a link with a usable access token, refreshing it first when it is about to
    /// expire. Null if the service isn't linked or has to be linked again.
    /// </summary>
    public async Task<LinkedAccount?> GetFreshAsync(string userName, string service, CancellationToken ct = default)
    {
        var link = await store.GetLinkAsync(userName, service);
        if (link == null || link.AccessToken == null || link.Status != LinkStatus.Linked)
            return null;
        if (link.ExpiresAt is { } expires && expires < DateTime.UtcNow + RefreshMargin)
            return await RefreshAsync(link, ct) ? link : null;
        return link;
    }

    /// <summary>Refreshes the access token in place and saves it. False if the link needs relinking.</summary>
    public async Task<bool> RefreshAsync(LinkedAccount link, CancellationToken ct = default)
    {
        var provider = ProviderCatalog.FindOAuth(link.Service);
        if (provider == null || link.RefreshToken == null)
            return false;
        try
        {
            var tokens = await oauth.RefreshAsync(provider, link.RefreshToken, ct);
            link.AccessToken = tokens.AccessToken;
            link.RefreshToken = tokens.RefreshToken;
            link.ExpiresAt = tokens.ExpiresAt;
            link.LastRefresh = DateTime.UtcNow;
            link.LastError = null;
            await store.SaveLinkAsync(link);
            return true;
        }
        catch (OAuthException ex) when (ex.NeedsRelink)
        {
            log.LogInformation("{Service} link for {User} needs relinking: {Error}", link.Service, link.UserName, ex.Error);
            await store.MarkNeedsRelinkAsync(link.Id, ex.Message);
            return false;
        }
    }

    /// <summary>Calls the service's test read and stores a one-line result for the page.</summary>
    public async Task<string> TestAsync(string userName, string service)
    {
        string result;
        try
        {
            var link = await GetFreshAsync(userName, service);
            if (link == null)
                result = "Not linked, or the link has expired. Link it again.";
            else if (service == ProviderCatalog.AppleMusicKey)
                result = await TestAppleMusicAsync(link);
            else
            {
                var provider = ProviderCatalog.FindOAuth(service)!;
                var (status, json) = await oauth.GetJsonAsync(TestUrlFor(provider, link), link.AccessToken!);
                string prefix = "";
                bool folderChosen = HasMusicFolder(link);
                if (provider.Key == "onedrive" && status == 404 && !folderChosen)
                {
                    // Many drives have no special Music folder, and a read-only app can't make one.
                    // Fall back to a top-level "Music" folder, which is where most people keep it.
                    (status, json) = await oauth.GetJsonAsync(FolderUrl(DefaultMusicFolder), link.AccessToken!);
                    if (status is >= 200 and < 300)
                        prefix = "No special Music folder on this drive, so using /Music. ";
                }
                result = status switch
                {
                    >= 200 and < 300 when json is { } j => "OK: " + prefix + provider.DescribeTest(j),
                    404 when provider.Key == "onedrive" && folderChosen =>
                        "Linked, but the chosen Music folder wasn't found (HTTP 404). Check the folder name.",
                    404 when provider.Key == "onedrive" =>
                        "Linked, but this drive has no Music folder (HTTP 404). Type your music folder in the Music folder box.",
                    401 => "The provider rejected the token (HTTP 401). Link it again.",
                    403 => "The provider refused access (HTTP 403). The app may need more scopes or approval.",
                    404 => "Linked, but the test item wasn't found (HTTP 404).",
                    429 => "The provider is rate limiting this app (HTTP 429). Try again later.",
                    _ => $"The provider answered HTTP {status}.",
                };
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or OAuthException or TaskCanceledException)
        {
            result = "Test failed: " + ex.Message;
        }
        await store.SetTestResultAsync(userName, service, result);
        return result;
    }

    /// <summary>OneDrive option: the folder that holds the user's music, instead of the Music special folder.</summary>
    public const string MusicFolderOption = "musicFolder";

    /// <summary>The folder tried when the drive has no special Music folder and none was chosen.</summary>
    public const string DefaultMusicFolder = "Music";

    static bool HasMusicFolder(LinkedAccount link) =>
        link.Options.TryGetValue(MusicFolderOption, out var folder) && folder.Length > 0;

    internal static string FolderUrl(string folder)
    {
        string path = string.Join('/', folder.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.EscapeDataString));
        return $"https://graph.microsoft.com/v1.0/me/drive/root:/{path}?$expand=children($select=name)";
    }

    static string TestUrlFor(OAuthProvider provider, LinkedAccount link) =>
        provider.Key == "onedrive" && HasMusicFolder(link)
            ? FolderUrl(link.Options[MusicFolderOption])
            : provider.TestUrl;

    /// <summary>Normalizes a OneDrive folder path typed by the user ("Music/Albums" or "/Music/Albums/").</summary>
    public static string? NormalizeFolderPath(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
            return "";
        var parts = input.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0)
            return "";
        if (parts.Any(p => p is "." or ".." || p.IndexOfAny(new[] { ':', '*', '?', '"', '<', '>', '|' }) >= 0) || input.Length > 400)
            return null;
        return string.Join('/', parts);
    }

    async Task<string> TestAppleMusicAsync(LinkedAccount link)
    {
        var (status, json) = await AppleGetAsync("/v1/me/library/songs?limit=1", link.AccessToken!);
        if (status is >= 200 and < 300 && json is { } j)
        {
            long total = j.TryGetProperty("meta", out var meta) ? ProviderCatalog.Int(meta, "total") : 0;
            return $"OK: {total} song(s) in your Apple Music library.";
        }
        if (status is 401 or 403)
        {
            await store.MarkNeedsRelinkAsync(link.Id, $"Apple Music answered HTTP {status}");
            return $"Apple Music refused the token (HTTP {status}). Link it again.";
        }
        return $"Apple Music answered HTTP {status}.";
    }

    Task<(int, JsonElement?)> AppleGetAsync(string path, string musicUserToken) =>
        oauth.GetJsonAsync(AppleMusicTokens.ApiBase + path, apple.GetDeveloperToken(),
            new Dictionary<string, string> { ["Music-User-Token"] = musicUserToken });

    /// <summary>Revokes the token where the provider allows it, then forgets the link.</summary>
    public async Task<bool> UnlinkAsync(string userName, string service)
    {
        var link = await store.GetLinkAsync(userName, service);
        if (link == null)
            return false;
        bool revoked = false;
        if (ProviderCatalog.FindOAuth(service) is { } provider && (link.RefreshToken ?? link.AccessToken) is { } token)
        {
            try
            {
                revoked = await oauth.RevokeAsync(provider, token);
            }
            catch (HttpRequestException ex)
            {
                log.LogWarning(ex, "Revoking the {Service} token failed; deleting it anyway", service);
            }
        }
        await store.DeleteLinkAsync(userName, service);
        if (service == "onedrive")
            await music.ClearAsync(userName);
        return revoked;
    }
}

/// <summary>Refreshes access tokens shortly before they expire, so adapters always find a good one.</summary>
public class TokenRefreshService(IServiceProvider services, ILogger<TokenRefreshService> log) : BackgroundService
{
    static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        do
        {
            try
            {
                var store = services.GetRequiredService<FederationStore>();
                var links = services.GetRequiredService<LinkService>();
                foreach (var link in await store.ListExpiringAsync(DateTime.UtcNow + LinkService.RefreshMargin + Interval))
                    await links.RefreshAsync(link, stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogWarning(ex, "Token refresh pass failed");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
