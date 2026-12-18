using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;

namespace Zune.Net.Federation.Providers;

public sealed record TokenResult(string AccessToken, string? RefreshToken, DateTime? ExpiresAt, string? Scope);

/// <summary>Thrown when a provider refuses a token request; <see cref="Error"/> is its OAuth error code.</summary>
public sealed class OAuthException(string error, string message) : Exception(message)
{
    public string Error { get; } = error;

    /// <summary>The refresh token is no longer good: the user has to link again.</summary>
    public bool NeedsRelink => Error is "invalid_grant" or "unauthorized_client" or "invalid_client";
}

/// <summary>PKCE (RFC 7636) and state values.</summary>
public static class Pkce
{
    public static string NewVerifier() => Base64Url(RandomNumberGenerator.GetBytes(48));

    public static string Challenge(string verifier) => Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));

    public static string NewState() => Base64Url(RandomNumberGenerator.GetBytes(32));

    public static string Base64Url(byte[] data) => WebEncoders.Base64UrlEncode(data);
}

/// <summary>The OAuth 2.0 calls shared by every provider.</summary>
public class OAuthClient(HttpClient http, IOptions<FederationOptions> options)
{
    readonly FederationOptions _options = options.Value;

    public OAuthClientOptions? ClientFor(OAuthProvider provider) =>
        _options.Providers.TryGetValue(provider.Key, out var c) && c.IsConfigured ? c : null;

    public string ScopesFor(OAuthProvider provider) =>
        ClientFor(provider)?.Scopes is { Length: > 0 } s ? s : provider.DefaultScopes;

    public string BuildAuthorizeUrl(OAuthProvider provider, string redirectUri, string state, string codeVerifier)
    {
        var client = ClientFor(provider) ?? throw new InvalidOperationException($"{provider.Name} is not configured.");
        var query = new Dictionary<string, string?>
        {
            ["client_id"] = client.ClientId,
            ["response_type"] = "code",
            ["redirect_uri"] = redirectUri,
            ["scope"] = ScopesFor(provider),
            ["state"] = state,
            ["code_challenge"] = Pkce.Challenge(codeVerifier),
            ["code_challenge_method"] = "S256",
        };
        foreach (var (k, v) in provider.ExtraAuthorizeParams)
            query[k] = v;
        return QueryHelpers.AddQueryString(provider.AuthorizeUrl, query);
    }

    public Task<TokenResult> ExchangeCodeAsync(OAuthProvider provider, string code, string redirectUri, string codeVerifier, CancellationToken ct = default) =>
        TokenRequestAsync(provider, new()
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["redirect_uri"] = redirectUri,
            ["code_verifier"] = codeVerifier,
        }, null, ct);

    public Task<TokenResult> RefreshAsync(OAuthProvider provider, string refreshToken, CancellationToken ct = default) =>
        TokenRequestAsync(provider, new()
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = refreshToken,
        }, refreshToken, ct);

    async Task<TokenResult> TokenRequestAsync(OAuthProvider provider, Dictionary<string, string> form, string? currentRefreshToken, CancellationToken ct)
    {
        var client = ClientFor(provider) ?? throw new InvalidOperationException($"{provider.Name} is not configured.");
        using var request = new HttpRequestMessage(HttpMethod.Post, provider.TokenUrl);
        bool hasSecret = !string.IsNullOrEmpty(client.ClientSecret);
        if (provider.ClientAuth == ClientAuth.Basic && hasSecret)
        {
            string basic = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{Uri.EscapeDataString(client.ClientId!)}:{Uri.EscapeDataString(client.ClientSecret!)}"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", basic);
        }
        else
        {
            form["client_id"] = client.ClientId!;
            if (hasSecret)
                form["client_secret"] = client.ClientSecret!;
        }
        request.Content = new FormUrlEncodedContent(form);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        using var response = await http.SendAsync(request, ct);
        string body = await response.Content.ReadAsStringAsync(ct);
        JsonElement json;
        try
        {
            json = JsonDocument.Parse(body).RootElement;
        }
        catch (JsonException)
        {
            throw new OAuthException("invalid_response", $"{provider.Name} answered the token request with HTTP {(int)response.StatusCode} and no JSON.");
        }

        if (!response.IsSuccessStatusCode || ProviderCatalog.Str(json, "access_token") is not { } accessToken)
        {
            string error = ProviderCatalog.Str(json, "error") ?? "invalid_response";
            string description = ProviderCatalog.Str(json, "error_description") ?? $"HTTP {(int)response.StatusCode}";
            throw new OAuthException(error, $"{provider.Name}: {error} ({description})");
        }

        long expiresIn = ProviderCatalog.Int(json, "expires_in");
        return new TokenResult(
            accessToken,
            // Providers that don't rotate refresh tokens leave it out of refresh replies.
            ProviderCatalog.Str(json, "refresh_token") ?? currentRefreshToken,
            expiresIn > 0 ? DateTime.UtcNow.AddSeconds(expiresIn) : null,
            ProviderCatalog.Str(json, "scope"));
    }

    /// <summary>Best effort: tells the provider to forget the token, where it has a revoke endpoint.</summary>
    public async Task<bool> RevokeAsync(OAuthProvider provider, string token, CancellationToken ct = default)
    {
        if (provider.RevokeUrl == null)
            return false;
        using var response = await http.PostAsync(provider.RevokeUrl,
            new FormUrlEncodedContent(new Dictionary<string, string> { ["token"] = token }), ct);
        return response.IsSuccessStatusCode;
    }

    /// <summary>GET with a bearer token. Returns the status code and the JSON body (if any).</summary>
    public async Task<(int Status, JsonElement? Json)> GetJsonAsync(string url, string accessToken,
        IReadOnlyDictionary<string, string>? headers = null, CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (headers != null)
            foreach (var (k, v) in headers)
                request.Headers.TryAddWithoutValidation(k, v);
        using var response = await http.SendAsync(request, ct);
        string body = await response.Content.ReadAsStringAsync(ct);
        JsonElement? json = null;
        try
        {
            if (body.Length > 0)
                json = JsonDocument.Parse(body).RootElement;
        }
        catch (JsonException)
        {
        }
        return ((int)response.StatusCode, json);
    }

    /// <summary>
    /// Reads the first <paramref name="length"/> bytes of a pre-authenticated download URL
    /// (no bearer token: OneDrive's download URLs carry their own authorization).
    /// </summary>
    public Task<byte[]> GetRangeAsync(string url, int length, CancellationToken ct = default) =>
        GetRangeAsync(url, 0, length, ct);

    /// <summary>Up to <paramref name="length"/> bytes of a file from <paramref name="offset"/> (an HTTP range request).</summary>
    public async Task<byte[]> GetRangeAsync(string url, long offset, int length, CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Range = new RangeHeaderValue(offset, offset + length - 1);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        var buffer = new byte[length];
        int total = 0, read;
        while (total < length && (read = await stream.ReadAsync(buffer.AsMemory(total, length - total), ct)) > 0)
            total += read;
        return buffer[..total];
    }
}
