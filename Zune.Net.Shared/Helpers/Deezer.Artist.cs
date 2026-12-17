using Flurl;
using Flurl.Http;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading.Tasks;

namespace Zune.Net.Helpers
{
    public static partial class Deezer
    {
        static readonly ConcurrentDictionary<string, string> s_artistPictures = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// The URL of Deezer's picture of an artist (500x500), found by name, or null. Cheap
        /// enough (no key, no one-a-second limit like MusicBrainz or Discogs) for the pictures
        /// in artist lists. Answers are remembered for the life of the service.
        /// </summary>
        public static async Task<string> FindArtistPictureUrl(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
                return null;
            if (s_artistPictures.TryGetValue(name, out var cached))
                return cached;

            string url = null;
            try
            {
                var result = await API_BASE.AppendPathSegments("search", "artist")
                    .SetQueryParam("q", name)
                    .SetQueryParam("limit", 5)
                    .WithTimeout(10)
                    .GetJsonAsync<JObject>();
                var hits = (result["data"] as JArray)?.ToList();
                var best = hits?.FirstOrDefault(a => Same(a.Value<string>("name"), name)) ?? hits?.FirstOrDefault();
                url = best?.Value<string>("picture_big");
                // Deezer's placeholder for artists without a picture has an empty hash in its path.
                if (url != null && url.Contains("/artist//"))
                    url = null;
            }
            catch (FlurlHttpException)
            {
                return null;   // don't remember failures (rate limit, network)
            }

            s_artistPictures[name] = url;
            return url;
        }
    }
}
