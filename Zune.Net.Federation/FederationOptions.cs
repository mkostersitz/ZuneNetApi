namespace Zune.Net.Federation;

/// <summary>Settings for the Linked Accounts service (configuration section <c>Federation</c>).</summary>
public class FederationOptions
{
    /// <summary>
    /// The address people open the page at, such as <c>https://accounts.example.ts.net</c>.
    /// Redirect URIs registered with each provider are built from it, so it must match
    /// what is registered there exactly. Empty: taken from each request.
    /// </summary>
    public string? PublicBaseUrl { get; set; }

    /// <summary>
    /// Key that other Zune services (and admin tools) send as <c>X-Zune-Admin-Key</c> to
    /// read tokens or add pending purchases. Empty: the /api endpoints are off.
    /// </summary>
    public string? AdminKey { get; set; }

    /// <summary>Where ASP.NET keeps the keys that protect the sign-in cookie.</summary>
    public string? KeysDirectory { get; set; }

    /// <summary>OAuth app registrations by provider key (onedrive, spotify, youtube, amazonmusic).</summary>
    public Dictionary<string, OAuthClientOptions> Providers { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public AppleMusicOptions AppleMusic { get; set; } = new();
}

public class OAuthClientOptions
{
    public string? ClientId { get; set; }
    public string? ClientSecret { get; set; }

    /// <summary>Space-separated scopes. Empty: the provider's defaults.</summary>
    public string? Scopes { get; set; }

    public bool IsConfigured => !string.IsNullOrWhiteSpace(ClientId);
}

public class AppleMusicOptions
{
    /// <summary>Apple Developer Team ID (10 characters).</summary>
    public string? TeamId { get; set; }

    /// <summary>ID of the MusicKit private key.</summary>
    public string? KeyId { get; set; }

    /// <summary>The MusicKit key (.p8 contents, PEM). Either this or <see cref="PrivateKeyFile"/>.</summary>
    public string? PrivateKey { get; set; }

    /// <summary>Path to the .p8 file inside the container.</summary>
    public string? PrivateKeyFile { get; set; }

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(TeamId) && !string.IsNullOrWhiteSpace(KeyId) &&
        (!string.IsNullOrWhiteSpace(PrivateKey) || !string.IsNullOrWhiteSpace(PrivateKeyFile));
}
