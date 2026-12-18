using System;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Zune.Net.Helpers
{
    /// <summary>
    /// Songs from a Zune account's linked OneDrive (phase 1 of the streaming-sources spec).
    /// Commerce hands the Zune software a song URL carrying the member id and a signature;
    /// catalog checks the signature, finds the member's OneDrive copy and streams it.
    /// Both use ZUNE_ADMIN_KEY: as the signing key, and to ask the Linked Accounts service
    /// (FEDERATION_URL, default http://federation:8080) for a download link.
    /// </summary>
    public static class LinkedMedia
    {
        static string? AdminKey => Environment.GetEnvironmentVariable("ZUNE_ADMIN_KEY") is { Length: > 0 } k ? k : null;

        static string FederationUrl =>
            (Environment.GetEnvironmentVariable("FEDERATION_URL") is { Length: > 0 } u ? u : "http://federation:8080").TrimEnd('/');

        /// <summary>Whether linked libraries can be used here (the admin key is set).</summary>
        public static bool Enabled => AdminKey != null;

        static readonly HttpClient s_http = new() { Timeout = TimeSpan.FromSeconds(20) };

        /// <summary>A signature over member and song, so one member can't download another's files.</summary>
        public static string? Sign(Guid memberId, Guid trackId)
        {
            if (AdminKey is not { } key)
                return null;
            using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes("zune-linked-media:" + key));
            byte[] mac = hmac.ComputeHash(Encoding.UTF8.GetBytes($"{memberId:N}:{trackId:N}"));
            return Convert.ToBase64String(mac, 0, 18).Replace('+', '-').Replace('/', '_');
        }

        public static bool Verify(Guid memberId, Guid trackId, string? signature)
        {
            if (string.IsNullOrEmpty(signature) || Sign(memberId, trackId) is not { } expected)
                return false;
            return CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(expected), Encoding.ASCII.GetBytes(signature));
        }

        /// <summary>The query string commerce appends to a song's download URL.</summary>
        public static string? SongQuery(Guid memberId, Guid trackId) =>
            Sign(memberId, trackId) is { } sig ? $"?member={memberId:N}&sig={Uri.EscapeDataString(sig)}" : null;

        /// <summary>A fresh download URL for a OneDrive file from the Linked Accounts service; null if gone.</summary>
        public static async Task<string?> GetOneDriveDownloadUrlAsync(string userName, string itemId, CancellationToken ct = default)
        {
            if (AdminKey is not { } key)
                return null;
            using var request = new HttpRequestMessage(HttpMethod.Get,
                $"{FederationUrl}/api/users/{Uri.EscapeDataString(userName)}/onedrive/items/{Uri.EscapeDataString(itemId)}/download");
            request.Headers.Add("X-Zune-Admin-Key", key);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using var response = await s_http.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
                return null;
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            return json.RootElement.TryGetProperty("url", out var url) ? url.GetString() : null;
        }
    }
}
