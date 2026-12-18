using System;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Zune.Net.Music
{
    /// <summary>
    /// How commerce and the catalog reach the Linked Accounts service (Zune.Net.Federation) for
    /// songs in a linked OneDrive. Off unless ZUNE_FEDERATION_URL (e.g. http://federation:8080)
    /// and ZUNE_ADMIN_KEY are set. See docs/protocol/music-downloads.md.
    /// </summary>
    public static class FederationMusicClient
    {
        static readonly HttpClient s_http = new(new SocketsHttpHandler { AllowAutoRedirect = false })
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };

        static string BaseUrl => Environment.GetEnvironmentVariable("ZUNE_FEDERATION_URL")?.TrimEnd('/');
        static string AdminKey => Environment.GetEnvironmentVariable("ZUNE_ADMIN_KEY");

        public static bool IsConfigured => !string.IsNullOrEmpty(BaseUrl) && !string.IsNullOrEmpty(AdminKey);

        static HttpRequestMessage Request(HttpMethod method, string path)
        {
            var request = new HttpRequestMessage(method, BaseUrl + path);
            request.Headers.Add("X-Zune-Admin-Key", AdminKey);
            return request;
        }

        /// <summary>
        /// A download ticket for a bought song, if the member has an indexed OneDrive; null
        /// otherwise (or when the Linked Accounts service doesn't answer within 3 seconds).
        /// </summary>
        public static async Task<string> GetDownloadTicketAsync(Guid memberId, Guid trackId)
        {
            if (!IsConfigured || memberId == Guid.Empty)
                return null;
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            using var request = Request(HttpMethod.Post, $"/api/members/{memberId}/downloads");
            request.Content = JsonContent.Create(new { trackId });
            using var response = await s_http.SendAsync(request, cts.Token);
            if (!response.IsSuccessStatusCode)
                return null;
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cts.Token));
            return doc.RootElement.TryGetProperty("ticket", out var t) ? t.GetString() : null;
        }

        /// <summary>
        /// Opens the member's OneDrive copy of a song (Range passed on). Null when the ticket is
        /// unknown or expired, or no file matches. The caller disposes the response.
        /// </summary>
        public static async Task<HttpResponseMessage> OpenDownloadAsync(string ticket, Guid trackId, string artist,
            string title, string album, TimeSpan duration, string range, CancellationToken ct)
        {
            if (!IsConfigured || string.IsNullOrEmpty(ticket))
                return null;
            string query = $"?artist={Uri.EscapeDataString(artist ?? "")}&title={Uri.EscapeDataString(title ?? "")}" +
                $"&album={Uri.EscapeDataString(album ?? "")}&durationMs={(long)duration.TotalMilliseconds}";
            var request = Request(HttpMethod.Get, $"/api/downloads/{Uri.EscapeDataString(ticket)}/{trackId}{query}");
            if (!string.IsNullOrEmpty(range))
                request.Headers.TryAddWithoutValidation("Range", range);
            HttpResponseMessage response;
            using (var headers = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                // The file can be large; only waiting for the headers is bounded.
                headers.CancelAfter(TimeSpan.FromSeconds(30));
                response = await s_http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, headers.Token);
            }
            request.Dispose();
            if (response.IsSuccessStatusCode)
                return response;
            response.Dispose();
            return null;
        }
    }
}
