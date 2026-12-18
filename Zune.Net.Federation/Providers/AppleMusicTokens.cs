using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace Zune.Net.Federation.Providers;

/// <summary>
/// Apple Music: a developer token (an ES256 JWT signed with the operator's MusicKit key)
/// plus a Music User Token that MusicKit on the Web hands to the Linked Accounts page.
/// Music User Tokens can't be refreshed; when Apple stops accepting one the user links again.
/// </summary>
public class AppleMusicTokens(IOptions<FederationOptions> options)
{
    public const string ApiBase = "https://api.music.apple.com";
    public const string MusicKitScript = "https://js-cdn.music.apple.com/musickit/v3/musickit.js";
    public const string ConsoleUrl = "https://developer.apple.com/account/resources/authkeys/list";
    public const string ManageAccessUrl = "https://music.apple.com/account/settings";

    /// <summary>Apple allows up to 6 months; a short life limits what a leaked page token is good for.</summary>
    static readonly TimeSpan DeveloperTokenLifetime = TimeSpan.FromHours(12);

    readonly AppleMusicOptions _options = options.Value.AppleMusic;
    readonly object _lock = new();
    string? _cached;
    DateTime _cachedUntil;

    public bool IsConfigured => _options.IsConfigured;

    public string GetDeveloperToken()
    {
        lock (_lock)
        {
            if (_cached != null && DateTime.UtcNow < _cachedUntil)
                return _cached;
            var now = DateTimeOffset.UtcNow;
            _cached = CreateDeveloperToken(_options.TeamId!, _options.KeyId!, LoadPrivateKey(), now, DeveloperTokenLifetime);
            _cachedUntil = now.UtcDateTime + DeveloperTokenLifetime - TimeSpan.FromMinutes(30);
            return _cached;
        }
    }

    string LoadPrivateKey()
    {
        if (!string.IsNullOrWhiteSpace(_options.PrivateKey))
            return _options.PrivateKey.Replace("\\n", "\n");
        return File.ReadAllText(_options.PrivateKeyFile!);
    }

    /// <summary>Builds the JWT Apple expects: header {alg ES256, kid}, claims {iss team, iat, exp}.</summary>
    internal static string CreateDeveloperToken(string teamId, string keyId, string privateKeyPem, DateTimeOffset now, TimeSpan lifetime)
    {
        string header = Segment(new { alg = "ES256", kid = keyId });
        string payload = Segment(new { iss = teamId, iat = now.ToUnixTimeSeconds(), exp = (now + lifetime).ToUnixTimeSeconds() });
        string signingInput = header + "." + payload;

        using var key = ECDsa.Create();
        key.ImportFromPem(privateKeyPem);
        // JWS wants the raw r||s form, which is .NET's default (IEEE P1363).
        byte[] signature = key.SignData(Encoding.ASCII.GetBytes(signingInput), HashAlgorithmName.SHA256);
        return signingInput + "." + Pkce.Base64Url(signature);
    }

    static string Segment(object value) => Pkce.Base64Url(JsonSerializer.SerializeToUtf8Bytes(value));
}
