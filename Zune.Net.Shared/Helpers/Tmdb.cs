using Flurl.Http;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Zune.Net.Helpers
{
    /// <summary>
    /// Movie metadata from The Movie Database (https://developer.themoviedb.org, free key for
    /// personal use: Constants.TMDB_API_KEY, set with set-keys.sh). Feeds the marketplace's
    /// movie pages. This product uses the TMDB API but is not endorsed or certified by TMDB.
    /// See docs/protocol/video.md.
    /// </summary>
    public static class Tmdb
    {
        private const string BASE = "https://api.themoviedb.org/3";
        private const string IMAGES = "https://image.tmdb.org/t/p/";

        // GUID ids for TMDB numbers, like TvMaze's: 544d4442 ("TMDB") - kind - 4000 - 8000 - id.
        public enum Kind { Movie = 1, Company = 2 }

        public static Guid ToGuid(Kind kind, long id) =>
            Guid.Parse($"544d4442-{(int)kind:x4}-4000-8000-{id:x12}");

        public static bool TryParse(string value, out Kind kind, out long id)
        {
            kind = default;
            id = 0;
            if (!Guid.TryParse(value, out var guid))
                return false;
            string s = guid.ToString("D");
            if (!s.StartsWith("544d4442-", StringComparison.Ordinal) || s.Substring(13, 10) != "-4000-8000")
                return false;
            kind = (Kind)Convert.ToInt32(s.Substring(9, 4), 16);
            id = Convert.ToInt64(s.Substring(24), 16);
            return Enum.IsDefined(kind);
        }

        public static bool IsConfigured => !string.IsNullOrEmpty(Constants.TMDB_API_KEY);

        private static readonly ConcurrentDictionary<string, (DateTime Time, object Value)> Cache = new();

        private static async Task<JObject> Get(string path, TimeSpan life, params (string Name, object Value)[] query)
        {
            var key = path + string.Concat(query.Select(q => $"&{q.Name}={q.Value}"));
            if (Cache.TryGetValue(key, out var hit) && DateTime.UtcNow - hit.Time < life)
                return (JObject)hit.Value;

            var request = (BASE + path)
                .WithHeader("User-Agent", "ZuneNetApi")
                .WithTimeout(20)
                .SetQueryParam("api_key", Constants.TMDB_API_KEY)
                .SetQueryParam("language", "en-US");
            foreach (var (name, value) in query)
                request = request.SetQueryParam(name, value);
            var result = JObject.Parse(await request.GetStringAsync());
            Cache[key] = (DateTime.UtcNow, result);
            return result;
        }

        private static async Task<List<JObject>> Results(string path, TimeSpan life, int count, params (string, object)[] query)
        {
            var movies = new List<JObject>();
            for (int page = 1; movies.Count < count && page <= 5; page++)
            {
                var result = await Get(path, life, query.Append(("page", (object)page)).ToArray());
                movies.AddRange(result["results"]?.OfType<JObject>() ?? []);
                if (page >= ((int?)result["total_pages"] ?? 1))
                    break;
            }

            return movies.Take(count).ToList();
        }

        private static readonly TimeSpan Lists = TimeSpan.FromHours(6);

        public static Task<List<JObject>> Trending(int count = 20) => Results("/trending/movie/week", Lists, count);
        public static Task<List<JObject>> Popular(int count = 20) => Results("/movie/popular", Lists, count, ("region", "US"));
        public static Task<List<JObject>> TopRated(int count = 20) => Results("/movie/top_rated", Lists, count, ("region", "US"));
        public static Task<List<JObject>> NowPlaying(int count = 20) => Results("/movie/now_playing", Lists, count, ("region", "US"));
        public static Task<List<JObject>> Upcoming(int count = 20) => Results("/movie/upcoming", Lists, count, ("region", "US"));

        public static Task<List<JObject>> Search(string query, int count = 50) =>
            Results("/search/movie", TimeSpan.FromHours(1), count, ("query", query), ("include_adult", "false"));

        public static Task<List<JObject>> Discover(int count, params (string, object)[] filter) =>
            Results("/discover/movie", Lists, count,
                filter.Concat(filter.Any(f => f.Item1 == "sort_by") ? [] : [("sort_by", (object)"popularity.desc")])
                    .Concat([("include_adult", (object)"false"), ("region", "US")]).ToArray());

        /// <summary>A movie with credits and US release dates (for the rating).</summary>
        public static Task<JObject> GetMovie(long id) =>
            Get($"/movie/{id}", TimeSpan.FromDays(1), ("append_to_response", "credits,release_dates"));

        public static Task<JObject> GetCompany(long id) => Get($"/company/{id}", TimeSpan.FromDays(7));

        public static async Task<List<(int Id, string Name)>> Genres()
        {
            var result = await Get("/genre/movie/list", TimeSpan.FromDays(7));
            return result["genres"]!.OfType<JObject>().Select(g => ((int)g["id"], (string)g["name"])).ToList();
        }

        /// <summary>The US certification (PG-13, R, ...), if TMDB has one.</summary>
        public static string Rating(JObject movie) =>
            movie["release_dates"]?["results"]?.OfType<JObject>()
                .FirstOrDefault(r => (string)r["iso_3166_1"] == "US")?["release_dates"]?
                .OfType<JObject>().Select(d => (string)d["certification"]).FirstOrDefault(c => !string.IsNullOrEmpty(c));

        public static string Poster(JToken movie, string size = "w500") => Image(movie, "poster_path", size);
        public static string Backdrop(JToken movie, string size = "w1280") => Image(movie, "backdrop_path", size);

        private static string Image(JToken movie, string field, string size) =>
            movie?[field] is JValue { Type: JTokenType.String } path ? IMAGES + size + (string)path : null;
    }
}
