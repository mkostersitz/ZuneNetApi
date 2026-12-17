using Flurl.Http;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace Zune.Net.Helpers
{
    /// <summary>
    /// TV metadata from TVMaze (https://www.tvmaze.com/api, free, no key, CC BY-SA).
    /// Feeds the marketplace's Videos and TV pages: shows, seasons, episodes, networks.
    /// There is nothing to buy or play; it's a catalog to browse.
    /// See docs/protocol/video.md.
    /// </summary>
    public static class TvMaze
    {
        private const string BASE = "https://api.tvmaze.com";

        // Zune wants GUID ids. TVMaze ids are numbers, so they're wrapped in a fixed pattern:
        // 54564d5a ("TVMZ") - kind - 4000 - 8000 - id. Version 4, so they never look like
        // Microsoft's legacy (version 1) catalog ids.
        public enum Kind { Show = 1, Episode = 2, Network = 3, WebChannel = 4, Season = 5 }

        public static Guid ToGuid(Kind kind, long id) =>
            Guid.Parse($"54564d5a-{(int)kind:x4}-4000-8000-{id:x12}");

        public static bool TryParse(string value, out Kind kind, out long id)
        {
            kind = default;
            id = 0;
            if (!Guid.TryParse(value, out var guid))
                return false;
            string s = guid.ToString("D");
            if (!s.StartsWith("54564d5a-", StringComparison.Ordinal) || s.Substring(13, 10) != "-4000-8000")
                return false;
            kind = (Kind)Convert.ToInt32(s.Substring(9, 4), 16);
            id = Convert.ToInt64(s.Substring(24), 16);
            return Enum.IsDefined(kind);
        }

        /// <summary>TVMaze's genres, used as the TV categories.</summary>
        public static readonly string[] Genres =
        [
            "Action", "Adult", "Adventure", "Anime", "Children", "Comedy", "Crime", "DIY", "Drama", "Espionage",
            "Family", "Fantasy", "Food", "History", "Horror", "Legal", "Medical", "Music", "Mystery", "Nature",
            "Romance", "Science-Fiction", "Sports", "Supernatural", "Thriller", "Travel", "War", "Western",
        ];

        private static IFlurlRequest Request(string path) =>
            (BASE + path).WithHeader("User-Agent", "ZuneNetApi").WithTimeout(20);

        private static readonly ConcurrentDictionary<string, (DateTime Time, object Value)> Cache = new();

        private static async Task<T> Cached<T>(string key, TimeSpan life, Func<Task<T>> load)
        {
            if (Cache.TryGetValue(key, out var hit) && DateTime.UtcNow - hit.Time < life)
                return (T)hit.Value;
            T value = await load();
            Cache[key] = (DateTime.UtcNow, value);
            return value;
        }

        /// <summary>
        /// Today's episodes (US broadcast and streaming schedules), each with its show.
        /// The shows in it, ranked by TVMaze's weight, stand in for a "top" chart.
        /// </summary>
        public static Task<List<JObject>> GetTodaysEpisodes() =>
            Cached("schedule", TimeSpan.FromHours(3), async () =>
            {
                var episodes = new List<JObject>();
                var tv = JArray.Parse(await Request("/schedule?country=US").GetStringAsync());
                episodes.AddRange(tv.OfType<JObject>());
                try
                {
                    var web = JArray.Parse(await Request("/schedule/web?country=US").GetStringAsync());
                    foreach (var episode in web.OfType<JObject>())
                    {
                        if (episode["show"] == null && episode["_embedded"]?["show"] is JObject show)
                            episode["show"] = show;
                        episodes.Add(episode);
                    }
                }
                catch (FlurlHttpException)
                {
                }

                return episodes.Where(e => e["show"] is JObject).ToList();
            });

        /// <summary>Shows on today's schedule, most popular first.</summary>
        public static async Task<List<JObject>> GetTopShows()
        {
            var episodes = await GetTodaysEpisodes();
            return episodes.Select(e => (JObject)e["show"])
                .GroupBy(s => (long)s["id"]).Select(g => g.First())
                .OrderByDescending(s => (int?)s["weight"] ?? 0)
                .ThenByDescending(s => s["rating"] is JObject r ? (double?)r["average"] ?? 0 : 0)
                .ToList();
        }

        /// <summary>Today's episodes of the most popular shows, one per show.</summary>
        public static async Task<List<JObject>> GetTopEpisodes()
        {
            var episodes = await GetTodaysEpisodes();
            return episodes.GroupBy(e => (long)e["show"]["id"]).Select(g => g.First())
                .OrderByDescending(e => (int?)e["show"]["weight"] ?? 0)
                .ToList();
        }

        public static Task<JObject> GetShow(long id) =>
            Cached("show/" + id, TimeSpan.FromHours(12), async () =>
                JObject.Parse(await Request($"/shows/{id}?embed[]=seasons").GetStringAsync()));

        /// <summary>A wide picture for a show (TVMaze "background", else "banner"), or null.</summary>
        public static Task<string> GetWideImageUrl(long showId) =>
            Cached("wide/" + showId, TimeSpan.FromDays(1), async () =>
            {
                var images = JArray.Parse(await Request($"/shows/{showId}/images").GetStringAsync()).OfType<JObject>().ToList();
                var pick = images.Where(i => (string)i["type"] == "background").OrderByDescending(i => (bool?)i["main"] ?? false).FirstOrDefault()
                           ?? images.FirstOrDefault(i => (string)i["type"] == "banner");
                return (string)pick?["resolutions"]?["original"]?["url"];
            });

        public static Task<List<JObject>> GetSeasonEpisodes(long seasonId) =>
            Cached("season/" + seasonId, TimeSpan.FromHours(12), async () =>
                JArray.Parse(await Request($"/seasons/{seasonId}/episodes").GetStringAsync()).OfType<JObject>().ToList());

        public static Task<JObject> GetEpisode(long id) =>
            Cached("episode/" + id, TimeSpan.FromHours(12), async () =>
                JObject.Parse(await Request($"/episodes/{id}?embed=show").GetStringAsync()));

        public static Task<JObject> GetNetwork(Kind kind, long id) =>
            Cached($"{kind}/{id}", TimeSpan.FromDays(1), async () =>
                JObject.Parse(await Request((kind == Kind.WebChannel ? "/webchannels/" : "/networks/") + id).GetStringAsync()));

        public static Task<List<JObject>> SearchShows(string query) =>
            Cached("search/" + query.ToLowerInvariant(), TimeSpan.FromHours(1), async () =>
                JArray.Parse(await Request("/search/shows").SetQueryParam("q", query).GetStringAsync())
                    .OfType<JObject>().Select(r => r["show"]).OfType<JObject>().ToList());

        /// <summary>The network (or streaming service) a show is on, as (kind, id, name).</summary>
        public static (Kind Kind, long Id, string Name)? NetworkOf(JObject show)
        {
            if (show?["network"] is JObject network)
                return (Kind.Network, (long)network["id"], (string)network["name"]);
            if (show?["webChannel"] is JObject channel)
                return (Kind.WebChannel, (long)channel["id"], (string)channel["name"]);
            return null;
        }

        private static readonly Regex Tags = new("<[^>]+>");

        /// <summary>TVMaze summaries are HTML; Zune shows plain text.</summary>
        public static string PlainText(string html) =>
            string.IsNullOrEmpty(html) ? null : System.Net.WebUtility.HtmlDecode(Tags.Replace(html, "")).Trim();

        public static string ImageUrl(JToken owner) =>
            owner is JObject o && o["image"] is JObject image
                ? (string)image["original"] ?? (string)image["medium"]
                : null;
    }
}
