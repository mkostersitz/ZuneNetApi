using Flurl;
using Flurl.Http;
using Newtonsoft.Json.Linq;
using System;
using System.Linq;
using System.Threading.Tasks;

namespace Zune.Net.Helpers
{
    public static partial class Deezer
    {
        /// <summary>
        /// The URL of Deezer's public 30 second MP3 preview for a song, or null. Searches by
        /// artist and title (and album when it helps pick between versions).
        /// </summary>
        public static async Task<string> FindPreviewUrl(string artist, string title, string album = null)
        {
            if (string.IsNullOrWhiteSpace(title))
                return null;

            string[] queries = string.IsNullOrWhiteSpace(artist)
                ? new[] { title }
                : new[] { $"artist:\"{artist}\" track:\"{title}\"", $"{artist} {title}" };

            foreach (var q in queries)
            {
                JObject result;
                try
                {
                    result = await API_BASE.AppendPathSegment("search")
                        .SetQueryParam("q", q)
                        .SetQueryParam("limit", 10)
                        .GetJsonAsync<JObject>();
                }
                catch (FlurlHttpException)
                {
                    continue;
                }

                var hits = (result["data"] as JArray)?
                    .Where(t => !string.IsNullOrEmpty(t.Value<string>("preview")))
                    .ToList();
                if (hits == null || hits.Count == 0)
                    continue;

                var best = hits.FirstOrDefault(t =>
                        Same(t.Value<string>("title"), title) &&
                        Same(t["album"]?.Value<string>("title"), album))
                    ?? hits.FirstOrDefault(t => Same(t.Value<string>("title"), title))
                    ?? hits[0];
                return best.Value<string>("preview");
            }
            return null;
        }

        static bool Same(string a, string b) =>
            a != null && b != null && string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);
    }
}
