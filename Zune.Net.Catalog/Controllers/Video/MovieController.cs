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
    /// The marketplace's movie pages, filled from TMDB (Movie, MovieList, ChartMovieList,
    /// MovieGenre, MovieStudio in VIDEODATA.SCHEMA.XML). Nothing can be bought, rented or
    /// played: there are no rights. Without a TMDB key every list is empty.
    /// See docs/protocol/video.md.
    /// </summary>
    [Route("")]
    public class MovieController(ZuneNetContext database) : Controller
    {
        private static readonly XNamespace A = "http://www.w3.org/2005/Atom";

        // Major studios (TMDB company ids) for the studio list.
        private static readonly (long Id, string Name)[] Studios =
        [
            (2, "Walt Disney Pictures"), (3, "Pixar"), (4, "Paramount Pictures"), (5, "Columbia Pictures"),
            (25, "20th Century Fox"), (33, "Universal Pictures"), (174, "Warner Bros. Pictures"),
            (420, "Marvel Studios"), (521, "DreamWorks Animation"), (1632, "Lionsgate"), (41077, "A24"),
            (3172, "Blumhouse Productions"), (10342, "Studio Ghibli"),
        ];

        // ---- Hubs and charts --------------------------------------------------------------

        /// <summary>
        /// The Movies page. Like the Videos hub, Zune asks music/collection/features/{target}
        /// for each entry (seen in the nginx log), so the hub lists the sections that
        /// TvController.FeatureCollection serves: the first is the rotator.
        /// </summary>
        [HttpGet, Route("music/hub/movie")]
        public IActionResult MovieHub() => CollectionHub("movie-hub", "Movies", "movie-");

        [HttpGet, Route("music/hub/movieTrailer")]
        public IActionResult TrailerHub() => CollectionHub("movietrailer-hub", "Movie Trailers", "trailer-");

        private IActionResult CollectionHub(string id, string title, string prefix)
        {
            var feed = Feed(id, title);
            if (Tmdb.IsConfigured)
                foreach (var (collectionId, collectionTitle, _) in TvController.MovieCollections.Where(c => c.Id.StartsWith(prefix)))
                    feed.Add(new XElement(A + "entry",
                        new XElement(A + "id", collectionId),
                        new XElement(A + "title", collectionTitle),
                        new XElement(A + "sequenceNumber", feed.Elements(A + "entry").Count()),
                        new XElement(A + "link", new XElement(A + "type", "featurecollection"), new XElement(A + "target", collectionId))));
            return Atom(feed);
        }

        /// <summary>"top purchases" on the Videos page.</summary>
        [HttpGet, Route("chart/zuneDownload/movie")]
        public Task<IActionResult> PurchaseChart([FromQuery] int chunkSize = 10) =>
            ChartFeed("chart-download-movie", "top movies", () => Tmdb.Popular(Size(chunkSize)));

        [HttpGet, Route("chart/zuneRental/movie")]
        public Task<IActionResult> RentalChart([FromQuery] int chunkSize = 10) =>
            ChartFeed("chart-rental-movie", "top rentals", () => Tmdb.TopRated(Size(chunkSize)));

        // ---- Lists ------------------------------------------------------------------------

        /// <summary>All movies (popular first, or newest with orderby=releaseDate), or a search (q=).</summary>
        [HttpGet, Route("movie")]
        public Task<IActionResult> Movies([FromQuery(Name = "q")] string query, [FromQuery] string orderby,
            [FromQuery] int chunkSize = 50)
        {
            query = Unescape(query);
            if (!string.IsNullOrWhiteSpace(query))
                return ListFeed("movie-search", query, () => Tmdb.Search(query, Size(chunkSize)));
            if ((orderby ?? "").Equals("releaseDate", StringComparison.OrdinalIgnoreCase))
                return ListFeed("movie", "new movies", () => Tmdb.NowPlaying(Size(chunkSize)));
            return ListFeed("movie", "movies", () => Tmdb.Popular(Size(chunkSize)));
        }

        [HttpGet, Route("movieTrailer")]
        public Task<IActionResult> Trailers([FromQuery] int chunkSize = 50) =>
            ListFeed("movieTrailer", "movie trailers", () => Tmdb.Upcoming(Size(chunkSize)));

        [HttpGet, Route("movieGenre")]
        public async Task<IActionResult> Genres()
        {
            var feed = Feed("movieGenre", "Genres");
            if (Tmdb.IsConfigured)
            {
                try
                {
                    foreach (var (id, name) in await Tmdb.Genres())
                        feed.Add(new XElement(A + "entry", new XElement(A + "id", id), new XElement(A + "title", name.ToLowerInvariant())));
                }
                catch (FlurlHttpException) { }
            }

            return Atom(feed);
        }

        [HttpGet, Route("movieGenre/{id:int}/movie")]
        [HttpGet, Route("movieGenre/{id:int}/movies")]
        public Task<IActionResult> GenreMovies(int id, [FromQuery] int chunkSize = 50) =>
            ListFeed("movieGenre-" + id, "movies", () => Tmdb.Discover(Size(chunkSize), ("with_genres", id)));

        [HttpGet, Route("movie/studio")]
        public IActionResult StudioList()
        {
            var feed = Feed("movie-studio", "Studios");
            if (Tmdb.IsConfigured)
                foreach (var (id, name) in Studios.OrderBy(s => s.Name))
                    feed.Add(new XElement(A + "entry",
                        new XElement(A + "id", Tmdb.ToGuid(Tmdb.Kind.Company, id)),
                        new XElement(A + "title", name)));
            return Atom(feed);
        }

        [HttpGet, Route("movie/studio/{id}")]
        public async Task<IActionResult> Studio(string id)
        {
            if (!Tmdb.TryParse(id, out var kind, out var companyId) || kind != Tmdb.Kind.Company || !Tmdb.IsConfigured)
                return NotFound();
            JObject company;
            try { company = await Tmdb.GetCompany(companyId); }
            catch (FlurlHttpException) { return NotFound(); }

            var entry = new XElement(A + "entry",
                new XAttribute(XNamespace.Xmlns + "a", A),
                new XElement(A + "id", id),
                new XElement(A + "title", (string)company["name"]));
            if (company["logo_path"] is JValue { Type: JTokenType.String } logo)
                await AddImage(entry, "https://image.tmdb.org/t/p/w500" + (string)logo);
            return Atom(entry);
        }

        [HttpGet, Route("movie/studio/{id}/movie")]
        [HttpGet, Route("movie/studio/{id}/movies")]
        public Task<IActionResult> StudioMovies(string id, [FromQuery] int chunkSize = 50)
        {
            if (!Tmdb.TryParse(id, out var kind, out var companyId) || kind != Tmdb.Kind.Company)
                return Task.FromResult<IActionResult>(NotFound());
            return ListFeed("studio-" + companyId, "movies", () => Tmdb.Discover(Size(chunkSize), ("with_companies", companyId)));
        }

        // ---- Specials (tv/short) ----------------------------------------------------------

        // TMDB keyword "stand-up comedy": the specials Zune listed under Videos > specials.
        private const int StandUpKeyword = 9716;

        /// <summary>Videos > specials: stand-up comedy specials, popular or newest first, or a search.</summary>
        [HttpGet, Route("tv/short")]
        [HttpGet, Route("tv/chart/zune/shorts")]
        public async Task<IActionResult> Specials([FromQuery(Name = "q")] string query, [FromQuery] string orderby,
            [FromQuery] int chunkSize = 50)
        {
            query = Unescape(query);
            var feed = Feed("tv-short", "specials");
            var movies = await LoadOrEmpty(() =>
                !string.IsNullOrWhiteSpace(query)
                    ? Tmdb.Search(query + " stand-up", Size(chunkSize))
                    : (orderby ?? "").Equals("releaseDate", StringComparison.OrdinalIgnoreCase)
                        ? Tmdb.Discover(Size(chunkSize), ("with_keywords", StandUpKeyword), ("sort_by", "primary_release_date.desc"),
                            ("primary_release_date.lte", DateTime.UtcNow.ToString("yyyy-MM-dd")), ("vote_count.gte", 5))
                        : Tmdb.Discover(Size(chunkSize), ("with_keywords", StandUpKeyword)));
            if ((orderby ?? "").Equals("title", StringComparison.OrdinalIgnoreCase))
                movies = movies.OrderBy(m => SortTitle((string)m["title"]), StringComparer.OrdinalIgnoreCase).ToList();
            int rank = 0;
            foreach (var movie in movies)
                feed.Add(await ShortEntry(movie, ++rank));
            return Atom(feed);
        }

        /// <summary>A special's page (ShortDetails reads /entry).</summary>
        [HttpGet, Route("tv/short/{id}")]
        public async Task<IActionResult> Special(string id)
        {
            if (!Tmdb.TryParse(id, out var kind, out var movieId) || kind != Tmdb.Kind.Movie || !Tmdb.IsConfigured)
                return NotFound();
            JObject movie;
            try { movie = await Tmdb.GetMovie(movieId); }
            catch (FlurlHttpException) { return NotFound(); }
            var entry = await ShortEntry(movie, 0);
            entry.Add(new XAttribute(XNamespace.Xmlns + "a", A));
            return Atom(entry);
        }

        private async Task<XElement> ShortEntry(JObject movie, int rank)
        {
            var entry = new XElement(A + "entry",
                new XElement(A + "id", Tmdb.ToGuid(Tmdb.Kind.Movie, (long)movie["id"])),
                new XElement(A + "title", (string)movie["title"]),
                new XElement(A + "sortTitle", SortTitle((string)movie["title"])),
                Text("content", (string)movie["overview"]),
                Date("releaseDate", (string)movie["release_date"]));
            if (Tmdb.Rating(movie) is { } rating)
                entry.Add(new XElement(A + "rating", rating));
            if (movie["production_companies"] is JArray companies && companies.Count > 0)
                entry.Add(new XElement(A + "productionCompany", (string)companies[0]["name"]));
            if ((int?)movie["runtime"] is int minutes and > 0)
                entry.Add(new XElement(A + "length", XmlConvert.ToString(TimeSpan.FromMinutes(minutes))));
            if (rank > 0)
                entry.Add(new XElement(A + "salesRank", rank));
            await AddImage(entry, Tmdb.Poster(movie));
            if (Tmdb.Backdrop(movie) is { } backdrop)
                entry.Add(new XElement(A + "backgroundImage", new XElement(A + "id", (await database.AddImageAsync(backdrop)).Id)));
            return entry;
        }

        // ---- Details ----------------------------------------------------------------------

        /// <summary>A movie's page (MovieDetails reads /entry).</summary>
        [HttpGet, Route("movie/{id}")]
        [HttpGet, Route("movieTrailer/{id}")]
        public async Task<IActionResult> Details(string id)
        {
            if (!Tmdb.TryParse(id, out var kind, out var movieId) || kind != Tmdb.Kind.Movie || !Tmdb.IsConfigured)
                return NotFound();
            JObject movie;
            try { movie = await Tmdb.GetMovie(movieId); }
            catch (FlurlHttpException) { return NotFound(); }

            var entry = await MovieEntry(movie, 0);
            entry.Add(new XAttribute(XNamespace.Xmlns + "a", A));
            return Atom(entry);
        }

        // ---- Building blocks --------------------------------------------------------------

        private async Task<IActionResult> ListFeed(string id, string title, Func<Task<List<JObject>>> load)
        {
            var feed = Feed(id, title);
            int rank = 0;
            foreach (var movie in await LoadOrEmpty(load))
                feed.Add(await MovieEntry(movie, ++rank));
            return Atom(feed);
        }

        /// <summary>ChartMovieList reads /feed/entry/movie.</summary>
        private async Task<IActionResult> ChartFeed(string id, string title, Func<Task<List<JObject>>> load)
        {
            var feed = Feed(id, title);
            int rank = 0;
            foreach (var movie in await LoadOrEmpty(load))
            {
                var inner = await MovieEntry(movie, ++rank);
                inner.Name = A + "movie";
                feed.Add(new XElement(A + "entry", new XElement(A + "id", inner.Element(A + "id")!.Value), inner));
            }

            return Atom(feed);
        }

        private async Task<XElement> MovieEntry(JObject movie, int rank)
        {
            var title = (string)movie["title"];
            var entry = new XElement(A + "entry",
                new XElement(A + "id", Tmdb.ToGuid(Tmdb.Kind.Movie, (long)movie["id"])),
                new XElement(A + "title", title),
                new XElement(A + "sortTitle", SortTitle(title)),
                Text("content", (string)movie["overview"]),
                Date("releaseDate", (string)movie["release_date"]));
            if (Tmdb.Rating(movie) is { } rating)
                entry.Add(new XElement(A + "rating", rating));
            if (movie["production_companies"] is JArray companies && companies.Count > 0)
                entry.Add(new XElement(A + "productionCompany", (string)companies[0]["name"]));
            if ((int?)movie["runtime"] is int minutes and > 0)
                entry.Add(new XElement(A + "duration", XmlConvert.ToString(TimeSpan.FromMinutes(minutes))));
            if (rank > 0)
                entry.Add(new XElement(A + "salesRank", rank));

            var contributors = new List<XElement>();
            if (movie["credits"] is JObject credits)
            {
                contributors.AddRange(credits["crew"]!.OfType<JObject>().Where(c => (string)c["job"] == "Director")
                    .Select(c => Contributor((string)c["name"], 2, "Director")));
                contributors.AddRange(credits["cast"]!.OfType<JObject>().Take(8)
                    .Select(c => Contributor((string)c["name"], 1, "Actor")));
            }

            if (contributors.Count > 0)
                entry.Add(new XElement(A + "contributors", contributors));

            var genres = movie["genres"] is JArray named
                ? named.OfType<JObject>().Select(g => ((int)g["id"], (string)g["name"]))
                : await GenreNames(movie["genre_ids"]?.Values<int>());
            if (genres.Any())
                entry.Add(new XElement(A + "genres", genres.Select(g =>
                    new XElement(A + "genre", new XElement(A + "id", g.Item1), new XElement(A + "title", g.Item2.ToLowerInvariant())))));

            await AddImage(entry, Tmdb.Poster(movie));
            return entry;
        }

        private static XElement Contributor(string name, int roleId, string roleName) =>
            new(A + "contributor", new XElement(A + "name", name), new XElement(A + "roleId", roleId), new XElement(A + "roleName", roleName));

        private static async Task<IEnumerable<(int, string)>> GenreNames(IEnumerable<int> ids)
        {
            if (ids == null)
                return [];
            try
            {
                var all = await Tmdb.Genres();
                return ids.Select(id => all.FirstOrDefault(g => g.Id == id)).Where(g => g.Name != null).ToList();
            }
            catch (FlurlHttpException) { return []; }
        }

        private static string SortTitle(string title)
        {
            foreach (var article in new[] { "The ", "A ", "An " })
                if (title != null && title.StartsWith(article, StringComparison.OrdinalIgnoreCase) && title.Length > article.Length)
                    return title[article.Length..];
            return title;
        }

        private static async Task<List<JObject>> LoadOrEmpty(Func<Task<List<JObject>>> load)
        {
            if (!Tmdb.IsConfigured)
                return new();
            try { return await load(); }
            catch (FlurlHttpException) { return new(); }
        }

        /// <summary>Stores the picture under an id image.catalog serves over http.</summary>
        private async Task AddImage(XElement element, string url)
        {
            if (string.IsNullOrEmpty(url))
                return;
            var image = await database.AddImageAsync(url);
            element.Add(new XElement(A + "image", new XElement(A + "id", image.Id)));
        }

        // Zune escapes search text twice (q=the%2520pump%2520club).
        private static string Unescape(string query) =>
            query != null && query.Contains('%') ? Uri.UnescapeDataString(query).Trim() : query?.Trim();

        private static int Size(int chunkSize) => Math.Clamp(chunkSize > 0 ? chunkSize : 20, 1, 100);

        private static XElement Feed(string id, string title) =>
            new(A + "feed",
                new XAttribute(XNamespace.Xmlns + "a", A),
                new XElement(A + "id", id),
                new XElement(A + "title", title),
                new XElement(A + "updated", XmlConvert.ToString(DateTime.UtcNow, XmlDateTimeSerializationMode.Utc)),
                new XElement(A + "author", new XElement(A + "name", "TMDB"), new XElement(A + "uri", "https://www.themoviedb.org")));

        private static XElement Text(string name, string value) =>
            string.IsNullOrEmpty(value) ? null : new XElement(A + name, new XAttribute("type", "text"), value);

        private static XElement Date(string name, string value) =>
            DateTime.TryParse(value, out var date)
                ? new XElement(A + name, XmlConvert.ToString(date, XmlDateTimeSerializationMode.Utc))
                : null;

        private ContentResult Atom(XElement element) =>
            Content(element.ToString(SaveOptions.DisableFormatting), "application/atom+xml", Encoding.UTF8);
    }
}
