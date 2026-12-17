using Flurl.Http;
using Microsoft.AspNetCore.Mvc;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;
using Zune.DB;
using Zune.Net.Helpers;

namespace Zune.Net.Catalog.Controllers.Video
{
    /// <summary>
    /// The marketplace's Videos and TV pages, filled from TVMaze. The client's data schemas
    /// (VIDEODATA.SCHEMA.XML in ZuneMarketplaceResources.dll) map these responses by XPath
    /// without namespaces. Nothing here can be bought or played: there are no rights.
    /// See docs/protocol/video.md.
    /// </summary>
    [Route("")]
    public class TvController(ZuneNetContext database) : Controller
    {
        private static readonly XNamespace A = "http://www.w3.org/2005/Atom";

        // ---- Hubs -------------------------------------------------------------------------

        /// <summary>
        /// The Videos home page. Like the music hub, it is organized in sections: Zune asks
        /// music/collection/features/{link target} for each hub entry (seen in the nginx log)
        /// and shows that feature list, so the hub is a list of feature collections.
        /// </summary>
        [HttpGet, Route("music/hub/video")]
        public IActionResult VideoHub() => CollectionHub("video-hub", "Videos");

        /// <summary>The TV page's features.</summary>
        [HttpGet, Route("music/hub/tvShow")]
        public IActionResult TvHub() => CollectionHub("tv-hub", "TV");

        private static readonly (string Id, string Title)[] HubCollections =
        [
            ("tv-featured", "featured"),
            ("tv-new-episodes", "new episodes"),
            ("tv-premieres", "new movies"),
        ];

        private IActionResult CollectionHub(string id, string title)
        {
            var feed = Feed(id, title);
            foreach (var (collectionId, collectionTitle) in HubCollections)
                feed.Add(new XElement(A + "entry",
                    new XElement(A + "id", collectionId),
                    new XElement(A + "title", collectionTitle),
                    new XElement(A + "sequenceNumber", feed.Elements(A + "entry").Count()),
                    new XElement(A + "link", new XElement(A + "type", "featurecollection"), new XElement(A + "target", collectionId))));
            return Atom(feed);
        }

        /// <summary>One section of the Videos hub, as a feature list.</summary>
        [HttpGet, Route("music/collection/features/{id}")]
        public async Task<IActionResult> FeatureCollection(string id)
        {
            var movieSection = MovieCollections.FirstOrDefault(c => c.Id == id);
            if (movieSection.Id == null && Tmdb.TryParse(id, out var movieKind, out _) && movieKind == Tmdb.Kind.Movie)
                movieSection = MovieCollections[0];   // older movie hub answers linked movies here
            if (movieSection.Id != null)
                return await MovieCollection(id, movieSection);

            var collection = HubCollections.FirstOrDefault(c => c.Id == id);
            if (collection.Id == null && TvMaze.TryParse(id, out var kind, out _) && kind == TvMaze.Kind.Show)
                collection = ("tv-featured", "featured");   // older hub answers linked shows here
            if (collection.Id == null)
                return NotFound();

            var feed = Feed(id, collection.Title);
            var shows = await TopShowsOrEmpty();
            switch (collection.Id)
            {
                case "tv-featured":
                    foreach (var show in shows.Take(PageSize))
                        feed.Add(await ShowFeature(show, feed));
                    break;

                case "tv-new-episodes":
                    List<JObject> episodes;
                    try { episodes = await TvMaze.GetTopEpisodes(); }
                    catch (FlurlHttpException) { episodes = new(); }
                    foreach (var episode in episodes.Skip(5).Take(PageSize))
                    {
                        var show = (JObject)episode["show"];
                        var target = TvMaze.ToGuid(TvMaze.Kind.Episode, (long)episode["id"]).ToString();
                        var entry = new XElement(A + "entry",
                            new XElement(A + "id", target),
                            new XElement(A + "title", (string)show["name"]),
                            Text("content", (string)episode["name"]),
                            new XElement(A + "sequenceNumber", feed.Elements(A + "entry").Count()),
                            new XElement(A + "link", new XElement(A + "type", "episode"), new XElement(A + "target", target)));
                        await AddFeatureImage(entry, show, episode);
                        feed.Add(entry);
                    }
                    break;

                case "tv-premieres" when Tmdb.IsConfigured:
                    // The strip under the rotator is "new movies" in the original store.
                    List<JObject> movies;
                    try { movies = await Tmdb.NowPlaying(PageSize * 2); }
                    catch (FlurlHttpException) { movies = new(); }
                    foreach (var movie in movies)
                    {
                        var target = Tmdb.ToGuid(Tmdb.Kind.Movie, (long)movie["id"]).ToString();
                        var entry = new XElement(A + "entry",
                            new XElement(A + "id", target),
                            new XElement(A + "title", (string)movie["title"]),
                            Text("content", (string)movie["overview"]),
                            new XElement(A + "sequenceNumber", feed.Elements(A + "entry").Count()),
                            new XElement(A + "link", new XElement(A + "type", "movie"), new XElement(A + "target", target)));
                        if (Tmdb.Poster(movie) is { } poster)
                            entry.Add(new XElement(A + "image", new XElement(A + "id", (await database.AddImageAsync(poster)).Id)));
                        feed.Add(entry);
                    }
                    break;

                case "tv-premieres":
                    var cutoff = DateTime.UtcNow.AddDays(-60);
                    var premieres = shows.Where(s => DateTime.TryParse((string)s["premiered"], out var d) && d >= cutoff).ToList();
                    foreach (var show in (premieres.Count >= PageSize ? premieres : shows.Skip(2 * PageSize)).Take(PageSize))
                        feed.Add(await ShowFeature(show, feed));
                    break;
            }

            return Atom(feed);
        }

        /// <summary>The Movies and Movie Trailers pages' sections, like the Videos hub.</summary>
        internal static readonly (string Id, string Title, bool Wide)[] MovieCollections =
        [
            ("movie-featured", "featured", true),
            ("movie-new", "new movies", false),
            ("movie-coming", "coming soon", false),
            ("trailer-featured", "featured", true),
            ("trailer-new", "new trailers", false),
        ];

        private async Task<IActionResult> MovieCollection(string id, (string Id, string Title, bool Wide) collection)
        {
            var feed = Feed(id, collection.Title);
            if (!Tmdb.IsConfigured)
                return Atom(feed);
            List<JObject> movies;
            try
            {
                movies = collection.Id switch
                {
                    "movie-featured" => await Tmdb.Trending(PageSize),
                    "movie-new" => await Tmdb.NowPlaying(PageSize * 2),
                    "trailer-featured" => await Tmdb.Upcoming(PageSize),
                    "trailer-new" => (await Tmdb.Upcoming(PageSize * 3)).Skip(PageSize).ToList(),
                    _ => (await Tmdb.Upcoming(PageSize * 3)).ToList(),
                };
            }
            catch (FlurlHttpException) { movies = new(); }

            foreach (var movie in movies)
            {
                var target = Tmdb.ToGuid(Tmdb.Kind.Movie, (long)movie["id"]).ToString();
                var entry = new XElement(A + "entry",
                    new XElement(A + "id", target),
                    new XElement(A + "title", (string)movie["title"]),
                    new XElement(A + "sortTitle", (string)movie["title"]),
                    Text("content", (string)movie["overview"]),
                    new XElement(A + "sequenceNumber", feed.Elements(A + "entry").Count()),
                    new XElement(A + "link", new XElement(A + "type", "movie"), new XElement(A + "target", target)));
                var url = (collection.Wide ? Tmdb.Backdrop(movie) : null) ?? Tmdb.Poster(movie);
                if (url != null)
                    entry.Add(new XElement(A + "image", new XElement(A + "id", (await database.AddImageAsync(url)).Id)));
                feed.Add(entry);
            }

            return Atom(feed);
        }

        // Each hub section is one page of the Videos rotator: a large tile and four small ones.
        private const int PageSize = 5;

        private async Task<XElement> ShowFeature(JObject show, XElement feed)
        {
            var showId = TvMaze.ToGuid(TvMaze.Kind.Show, (long)show["id"]).ToString();
            var entry = new XElement(A + "entry",
                new XElement(A + "id", showId),
                new XElement(A + "title", (string)show["name"]),
                new XElement(A + "sortTitle", (string)show["name"]),
                Text("content", TvMaze.PlainText((string)show["summary"])),
                new XElement(A + "sequenceNumber", feed.Elements(A + "entry").Count()),
                new XElement(A + "link", new XElement(A + "type", "series"), new XElement(A + "target", showId)));
            await AddFeatureImage(entry, show, null);
            return entry;
        }

        /// <summary>Rotator tiles are landscape: prefer the show's wide picture, then the episode still, then the poster.</summary>
        private async Task AddFeatureImage(XElement entry, JObject show, JObject episode)
        {
            string url = null;
            try { url = await TvMaze.GetWideImageUrl((long)show["id"]); }
            catch (FlurlHttpException) { }
            url ??= TvMaze.ImageUrl(episode) ?? TvMaze.ImageUrl(show);
            if (url == null)
                return;
            var image = await database.AddImageAsync(url);
            entry.Add(new XElement(A + "image", new XElement(A + "id", image.Id)));
        }

        /// <summary>Hubs and lists there is no source for yet: an empty feed, not a 404.</summary>
        [HttpGet, Route("music/hub/musicVideo")]
        [HttpGet, Route("tv/chart/zune/shorts")]
        [HttpGet, Route("tv/short")]
        public IActionResult Empty() => Atom(Feed("empty", ""));

        // ---- Charts -----------------------------------------------------------------------

        [HttpGet, Route("tv/chart/zune/series")]
        public async Task<IActionResult> TopSeries([FromQuery] int chunkSize = 0, [FromQuery] int count = 0)
        {
            var feed = Feed("tv-chart-series", "Top TV series");
            int rank = 1;
            foreach (var show in (await TopShowsOrEmpty()).Take(Size(chunkSize, count, 25)))
                feed.Add(await SeriesEntry(show, rank++));
            return Atom(feed);
        }

        [HttpGet, Route("tv/chart/zune/episodes")]
        public async Task<IActionResult> TopEpisodes([FromQuery] int chunkSize = 0, [FromQuery] int count = 0)
        {
            List<JObject> episodes;
            try { episodes = await TvMaze.GetTopEpisodes(); }
            catch (FlurlHttpException) { episodes = new(); }

            var feed = Feed("tv-chart-episodes", "Top TV episodes");
            int rank = 1;
            foreach (var episode in episodes.Take(Size(chunkSize, count, 25)))
                feed.Add(await EpisodeEntry(episode, (JObject)episode["show"], rank++));
            return Atom(feed);
        }

        // ---- Networks and categories ------------------------------------------------------

        /// <summary>Networks and streaming services of today's popular shows.</summary>
        [HttpGet, Route("tv/network")]
        public async Task<IActionResult> Networks()
        {
            var feed = Feed("tv-networks", "Networks");
            var networks = (await TopShowsOrEmpty()).Select(TvMaze.NetworkOf).Where(n => n != null).Select(n => n.Value)
                .GroupBy(n => (n.Kind, n.Id)).Select(g => g.First()).OrderBy(n => n.Name, StringComparer.OrdinalIgnoreCase);
            foreach (var n in networks)
                feed.Add(new XElement(A + "entry",
                    new XElement(A + "id", TvMaze.ToGuid(n.Kind, n.Id)),
                    new XElement(A + "title", n.Name)));
            return Atom(feed);
        }

        [HttpGet, Route("tv/network/{id}")]
        public async Task<IActionResult> Network(string id)
        {
            if (!TvMaze.TryParse(id, out var kind, out var number) || kind is not (TvMaze.Kind.Network or TvMaze.Kind.WebChannel))
                return NotFound();
            JObject network;
            try { network = await TvMaze.GetNetwork(kind, number); }
            catch (FlurlHttpException) { return NotFound(); }

            return Atom(new XElement(A + "entry",
                new XElement(A + "id", id),
                new XElement(A + "title", (string)network["name"])));
        }

        /// <summary>Series on a network (from today's schedule: TVMaze has no per-network list).</summary>
        [HttpGet, Route("tv/network/{id}/series")]
        [HttpGet, Route("tv/network/{id}/episode")]
        public async Task<IActionResult> NetworkItems(string id, [FromQuery] int chunkSize = 0, [FromQuery] int count = 0)
        {
            if (!TvMaze.TryParse(id, out var kind, out var number))
                return NotFound();
            bool episodes = Request.Path.Value!.EndsWith("/episode", StringComparison.OrdinalIgnoreCase)
                            || Request.Path.Value!.EndsWith("/episode/", StringComparison.OrdinalIgnoreCase);
            return await ShowList("tv-network-" + number, s => TvMaze.NetworkOf(s) is { } n && n.Kind == kind && n.Id == number,
                episodes, Size(chunkSize, count, 50));
        }

        [HttpGet, Route("tv/category")]
        public IActionResult Categories()
        {
            var feed = Feed("tv-categories", "Categories");
            foreach (var genre in TvMaze.Genres)
                feed.Add(new XElement(A + "entry",
                    new XElement(A + "id", CategoryId(genre)),
                    new XElement(A + "title", genre.ToLowerInvariant())));
            return Atom(feed);
        }

        [HttpGet, Route("tv/category/{id}/series")]
        [HttpGet, Route("tv/category/{id}/episode")]
        public async Task<IActionResult> CategoryItems(string id, [FromQuery] int chunkSize = 0, [FromQuery] int count = 0)
        {
            var genre = TvMaze.Genres.FirstOrDefault(g => CategoryId(g) == id.ToLowerInvariant());
            if (genre == null)
                return NotFound();
            bool episodes = Request.Path.Value!.TrimEnd('/').EndsWith("/episode", StringComparison.OrdinalIgnoreCase);
            return await ShowList("tv-category-" + id, s => s["genres"]?.Values<string>().Contains(genre) == true,
                episodes, Size(chunkSize, count, 50));
        }

        private static string CategoryId(string genre) => genre.ToLowerInvariant().Replace("-", "");

        private async Task<IActionResult> ShowList(string id, Func<JObject, bool> filter, bool episodes, int size)
        {
            var feed = Feed(id, "");
            if (episodes)
            {
                List<JObject> all;
                try { all = await TvMaze.GetTopEpisodes(); }
                catch (FlurlHttpException) { all = new(); }
                foreach (var episode in all.Where(e => filter((JObject)e["show"])).Take(size))
                    feed.Add(await EpisodeEntry(episode, (JObject)episode["show"], 0));
            }
            else
            {
                foreach (var show in (await TopShowsOrEmpty()).Where(filter).Take(size))
                    feed.Add(await SeriesEntry(show, 0));
            }

            return Atom(feed);
        }

        // ---- Series, seasons, episodes ----------------------------------------------------

        /// <summary>A series page: the series itself in /feed, its seasons as entries.</summary>
        [HttpGet, Route("tv/series/{id}")]
        public async Task<IActionResult> Series(string id)
        {
            if (!TvMaze.TryParse(id, out var kind, out var number) || kind != TvMaze.Kind.Show)
                return NotFound();
            JObject show;
            try { show = await TvMaze.GetShow(number); }
            catch (FlurlHttpException) { return NotFound(); }

            var feed = Feed(id, (string)show["name"]);
            feed.Add(new XElement(A + "sortTitle", (string)show["name"]));
            AddSeriesFields(feed, show);
            await AddImage(feed, show);

            var seasons = show["_embedded"]?["seasons"]?.OfType<JObject>() ?? Enumerable.Empty<JObject>();
            foreach (var season in seasons)
            {
                var entry = new XElement(A + "entry",
                    new XElement(A + "id", (int?)season["number"] ?? 0),
                    Date("releaseDate", (string)season["premiereDate"]),
                    new XElement(A + "episodeCount", (int?)season["episodeOrder"] ?? 0),
                    Text("content", TvMaze.PlainText((string)season["summary"])),
                    new XElement(A + "isComplete", string.IsNullOrEmpty((string)season["endDate"]) ? "false" : "true"));
                await AddImage(entry, season);
                feed.Add(entry);
            }

            return Atom(feed);
        }

        [HttpGet, Route("tv/series/{id}/seasons/{season}/episodes")]
        public async Task<IActionResult> SeasonEpisodes(string id, int season)
        {
            if (!TvMaze.TryParse(id, out var kind, out var number) || kind != TvMaze.Kind.Show)
                return NotFound();
            JObject show;
            try { show = await TvMaze.GetShow(number); }
            catch (FlurlHttpException) { return NotFound(); }

            var tvSeason = show["_embedded"]?["seasons"]?.OfType<JObject>().FirstOrDefault(s => (int?)s["number"] == season);
            var feed = Feed($"{id}-season-{season}", $"{show["name"]} season {season}");
            if (tvSeason != null)
                foreach (var episode in await TvMaze.GetSeasonEpisodes((long)tvSeason["id"]))
                    feed.Add(await EpisodeEntry(episode, show, 0));
            return Atom(feed);
        }

        [HttpGet, Route("tv/episode/{id}")]
        public async Task<IActionResult> Episode(string id)
        {
            if (!TvMaze.TryParse(id, out var kind, out var number) || kind != TvMaze.Kind.Episode)
                return NotFound();
            JObject episode;
            try { episode = await TvMaze.GetEpisode(number); }
            catch (FlurlHttpException) { return NotFound(); }

            var show = episode["_embedded"]?["show"] as JObject;
            var entry = await EpisodeEntry(episode, show, 0);
            entry.Add(new XElement(A + "season",
                new XElement(A + "id", (int?)episode["season"] ?? 0),
                new XElement(A + "number", (int?)episode["season"] ?? 0)));
            return Atom(entry);
        }

        /// <summary>TV search (the Videos search pivot asks tv/series?q=).</summary>
        [HttpGet, Route("tv/series")]
        public async Task<IActionResult> SearchSeries([FromQuery(Name = "q")] string query)
        {
            var feed = Feed("tv-series-search", query ?? "");
            if (!string.IsNullOrWhiteSpace(query))
            {
                List<JObject> shows;
                try { shows = await TvMaze.SearchShows(query.Trim()); }
                catch (FlurlHttpException) { shows = new(); }
                foreach (var show in shows.Take(25))
                    feed.Add(await SeriesEntry(show, 0));
            }

            return Atom(feed);
        }

        // ---- Building blocks --------------------------------------------------------------

        private async Task<XElement> SeriesEntry(JObject show, int rank)
        {
            var entry = new XElement(A + "entry",
                new XElement(A + "id", TvMaze.ToGuid(TvMaze.Kind.Show, (long)show["id"])),
                new XElement(A + "title", (string)show["name"]),
                new XElement(A + "sortTitle", (string)show["name"]));
            AddSeriesFields(entry, show);
            if (rank > 0)
                entry.Add(new XElement(A + "salesRank", rank));
            await AddImage(entry, show);
            return entry;
        }

        private static void AddSeriesFields(XElement element, JObject show)
        {
            element.Add(Text("content", TvMaze.PlainText((string)show["summary"])));
            element.Add(Date("releaseDate", (string)show["premiered"]));
            if (show["_embedded"]?["seasons"] is JArray seasons)
                element.Add(new XElement(A + "seasonCount", seasons.Count));
            if (TvMaze.NetworkOf(show) is { } network)
            {
                element.Add(new XElement(A + "network",
                    new XElement(A + "id", TvMaze.ToGuid(network.Kind, network.Id)),
                    new XElement(A + "title", network.Name)));
                element.Add(new XElement(A + "productionCompany", network.Name));
            }

            var genres = show["genres"]?.Values<string>().Where(TvMaze.Genres.Contains).ToList();
            if (genres is { Count: > 0 })
                element.Add(new XElement(A + "categories", genres.Select(g =>
                    new XElement(A + "category", new XElement(A + "id", CategoryId(g)), new XElement(A + "title", g.ToLowerInvariant())))));
        }

        private async Task<XElement> EpisodeEntry(JObject episode, JObject show, int rank)
        {
            var entry = new XElement(A + "entry",
                new XElement(A + "id", TvMaze.ToGuid(TvMaze.Kind.Episode, (long)episode["id"])),
                new XElement(A + "title", (string)episode["name"]),
                new XElement(A + "sortTitle", (string)episode["name"]),
                Text("content", TvMaze.PlainText((string)episode["summary"])),
                Date("releaseDate", (string)episode["airdate"]),
                new XElement(A + "episodeNumber", (int?)episode["number"] ?? 0),
                new XElement(A + "seasonNumber", (int?)episode["season"] ?? 0));
            if ((int?)episode["runtime"] is int minutes and > 0)
                entry.Add(new XElement(A + "length", XmlConvert.ToString(TimeSpan.FromMinutes(minutes))));
            if (rank > 0)
                entry.Add(new XElement(A + "salesRank", rank));
            if (show != null)
            {
                entry.Add(new XElement(A + "series",
                    new XElement(A + "id", TvMaze.ToGuid(TvMaze.Kind.Show, (long)show["id"])),
                    new XElement(A + "title", (string)show["name"])));
                if (TvMaze.NetworkOf(show) is { } network)
                    entry.Add(new XElement(A + "network",
                        new XElement(A + "id", TvMaze.ToGuid(network.Kind, network.Id)),
                        new XElement(A + "title", network.Name)));
            }

            // Episode stills are often missing; fall back to the show's poster.
            await AddImage(entry, TvMaze.ImageUrl(episode) != null ? episode : show);
            return entry;
        }

        /// <summary>
        /// Stores the picture under an id image.catalog serves over http (the Zune PC can't
        /// load https images) and adds image/id.
        /// </summary>
        private async Task AddImage(XElement element, JToken owner)
        {
            var url = TvMaze.ImageUrl(owner);
            if (string.IsNullOrEmpty(url))
                return;
            var image = await database.AddImageAsync(url);
            element.Add(new XElement(A + "image", new XElement(A + "id", image.Id)));
        }

        private async Task<List<JObject>> TopShowsOrEmpty()
        {
            try { return await TvMaze.GetTopShows(); }
            catch (FlurlHttpException) { return new(); }
        }

        private static int Size(int chunkSize, int count, int max) =>
            Math.Clamp(chunkSize > 0 ? chunkSize : count > 0 ? count : max, 1, max);

        private static XElement Feed(string id, string title) =>
            new(A + "feed",
                new XAttribute(XNamespace.Xmlns + "a", A),
                new XElement(A + "id", id),
                new XElement(A + "title", title),
                new XElement(A + "updated", XmlConvert.ToString(DateTime.UtcNow, XmlDateTimeSerializationMode.Utc)),
                new XElement(A + "author", new XElement(A + "name", "TVMaze"), new XElement(A + "uri", "https://www.tvmaze.com")));

        private static XElement Text(string name, string value) =>
            string.IsNullOrEmpty(value) ? null : new XElement(A + name, new XAttribute("type", "text"), value);

        private static XElement Date(string name, string value) =>
            DateTime.TryParse(value, out var date)
                ? new XElement(A + name, XmlConvert.ToString(date, XmlDateTimeSerializationMode.Utc))
                : null;

        private ContentResult Atom(XElement element)
        {
            if (element.Attribute(XNamespace.Xmlns + "a") == null)
                element.Add(new XAttribute(XNamespace.Xmlns + "a", A));
            return Content(element.ToString(SaveOptions.DisableFormatting), "application/atom+xml", Encoding.UTF8);
        }
    }
}
