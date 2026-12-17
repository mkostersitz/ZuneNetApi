using Microsoft.AspNetCore.Mvc;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace Zune.Net.Catalog.Controllers.Apps
{
    /// <summary>
    /// The marketplace's Apps pages for the Zune HD: the 62 games and apps Microsoft released
    /// (Resources/zunehd-apps.json, from Wikipedia's "List of Zune applications", CC BY-SA).
    /// The client's data schemas are in MARKETPLACEDATA.SCHEMA.XML (ZuneHDApp, ZuneHDAppData,
    /// AppGenre, EditorialLists). Nothing can be downloaded: there are no offers.
    /// Windows Phone apps (clientType=WinMobile 7.1) get empty lists. See docs/protocol/apps.md.
    /// </summary>
    [Route("")]
    public class AppsController : Controller
    {
        private static readonly XNamespace A = "http://www.w3.org/2005/Atom";

        private record App(Guid Id, string Kind, string Title, string Developer, string Genre, DateTime? Released,
            string Version, string Description)
        {
            public string GenreId => GenreIdOf(Kind, Genre);
        }

        private static readonly Lazy<(List<App> Apps, string Source)> Catalog = new(Load);

        private static (List<App>, string) Load()
        {
            using var stream = typeof(AppsController).Assembly.GetManifestResourceStream("zunehd-apps.json")!;
            using var reader = new StreamReader(stream);
            var doc = JObject.Parse(reader.ReadToEnd());
            var apps = doc["apps"]!.OfType<JObject>().Select(a => new App(
                IdOf((string)a["title"]),
                (string)a["kind"],
                (string)a["title"],
                (string)a["developer"],
                (string)a["genre"],
                DateTime.TryParse((string)a["released"], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var d) ? d : null,
                (string)a["version"],
                (string)a["description"])).ToList();
            return (apps, (string)doc["source"]);
        }

        /// <summary>A stable GUID per title (version 4 bits, so never mistaken for a legacy Microsoft id).</summary>
        private static Guid IdOf(string title)
        {
            var bytes = MD5.HashData(Encoding.UTF8.GetBytes("zunehd-app:" + title));
            bytes[7] = (byte)((bytes[7] & 0x0F) | 0x40);
            bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
            return new Guid(bytes);
        }

        private static string GenreIdOf(string kind, string genre) =>
            (kind == "game" ? "apps.games." : "apps.") + genre.ToLowerInvariant().Replace(" ", "");

        private static List<App> Apps => Catalog.Value.Apps;

        private bool IsWindowsPhone =>
            Request.Query["clientType"].ToString().StartsWith("WinMobile", StringComparison.OrdinalIgnoreCase)
            || Request.Path.Value!.Contains("WinMobile", StringComparison.OrdinalIgnoreCase);

        // ---- Hub --------------------------------------------------------------------------

        /// <summary>The Apps home page: editorial lists of games and apps.</summary>
        [HttpGet, Route("music/hub/game")]
        public IActionResult Hub()
        {
            var feed = Feed("apps-hub", "Apps");
            var newest = Apps.OrderByDescending(a => a.Released).Take(8);
            var games = Apps.Where(a => a.Kind == "game" && a.Developer.StartsWith("Microsoft")).OrderBy(a => a.Released).Take(8);
            var apps = Apps.Where(a => a.Kind == "app").OrderBy(a => a.Title, StringComparer.OrdinalIgnoreCase).Take(8);
            foreach (var (id, title, items) in new[] { ("apps-new", "new", newest), ("apps-classic-games", "classic games", games), ("apps-apps", "apps", apps) })
                feed.Add(new XElement(A + "entry",
                    new XElement(A + "id", id),
                    new XElement(A + "title", title),
                    new XElement(A + "link", new XElement(A + "type", "hub"), new XElement(A + "target", id)),
                    new XElement(A + "editorialItems", items.Select(app => new XElement(A + "editorialItem",
                        new XElement(A + "id", app.Id),
                        new XElement(A + "title", app.Title),
                        new XElement(A + "sortTitle", app.Title),
                        Text("content", app.Description ?? $"{app.Genre} game by {app.Developer}"),
                        new XElement(A + "link", new XElement(A + "type", "application"), new XElement(A + "target", app.Id)))))));
            return Atom(feed);
        }

        /// <summary>The Windows Phone apps hub: that store is gone.</summary>
        [HttpGet, Route("clientTypes/{clientType}/hubTypes/apps/hub")]
        public IActionResult WindowsPhoneHub() => Atom(Feed("winphone-hub", "Apps"));

        // ---- Categories -------------------------------------------------------------------

        /// <summary>Top level: games, plus the app genres.</summary>
        [HttpGet, Route("appCategories")]
        public IActionResult Categories()
        {
            var feed = Feed("appCategories", "Categories");
            if (IsWindowsPhone)
                return Atom(feed);
            feed.Add(Category("apps.games", "games"));
            foreach (var genre in Apps.Where(a => a.Kind == "app").Select(a => a.Genre).Distinct().OrderBy(g => g))
                feed.Add(Category(GenreIdOf("app", genre), genre));
            return Atom(feed);
        }

        /// <summary>Game genres (appCategories/apps.games), or one app genre's details.</summary>
        [HttpGet, Route("appCategories/{id}")]
        public IActionResult Category(string id)
        {
            var feed = Feed(id, id);
            if (IsWindowsPhone)
                return Atom(feed);
            if (id.Equals("apps.games", StringComparison.OrdinalIgnoreCase))
            {
                feed.Element(A + "title")!.Value = "games";
                foreach (var genre in Apps.Where(a => a.Kind == "game").Select(a => a.Genre).Distinct().OrderBy(g => g))
                    feed.Add(Category(GenreIdOf("game", genre), genre));
            }

            return Atom(feed);
        }

        [HttpGet, Route("appCategories/{id}/apps")]
        public IActionResult CategoryApps(string id, [FromQuery] string orderby)
        {
            IEnumerable<App> apps = IsWindowsPhone ? Enumerable.Empty<App>()
                : id.Equals("apps.games", StringComparison.OrdinalIgnoreCase) ? Apps.Where(a => a.Kind == "game")
                : Apps.Where(a => a.GenreId.Equals(id, StringComparison.OrdinalIgnoreCase));
            return List(id, apps, orderby);
        }

        // ---- Lists, search, details -------------------------------------------------------

        /// <summary>All apps (with orderby), or a search (q=).</summary>
        [HttpGet, Route("apps")]
        public IActionResult AllApps([FromQuery(Name = "q")] string query, [FromQuery] string orderby)
        {
            IEnumerable<App> apps = IsWindowsPhone ? Enumerable.Empty<App>() : Apps;
            if (!string.IsNullOrWhiteSpace(query))
            {
                var words = query.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                apps = apps.Where(a => words.All(w =>
                    a.Title.Contains(w, StringComparison.OrdinalIgnoreCase)
                    || a.Developer.Contains(w, StringComparison.OrdinalIgnoreCase)
                    || a.Genre.Contains(w, StringComparison.OrdinalIgnoreCase)));
            }

            return List("apps", apps, orderby);
        }

        /// <summary>An app's page: the app in /feed, its version in /feed/entry.</summary>
        [HttpGet, Route("apps/{id}")]
        public IActionResult Details(string id)
        {
            var app = Guid.TryParse(id, out var guid) ? Apps.FirstOrDefault(a => a.Id == guid) : null;
            if (app == null)
                return NotFound();

            var feed = Feed(app.Id.ToString(), app.Title);
            feed.Add(new XElement(A + "sortTitle", app.Title));
            AddFields(feed, app);
            feed.Add(Text("content", Describe(app)));
            feed.Add(new XElement(A + "copyright", $"© {app.Developer}"));
            feed.Add(new XElement(A + "entry",
                new XElement(A + "id", app.Id),
                new XElement(A + "version", app.Version)));
            return Atom(feed);
        }

        [HttpGet, Route("apps/{id}/reviews")]
        public IActionResult Reviews(string id) => Atom(Feed(id + "-reviews", "Reviews"));

        private IActionResult List(string id, IEnumerable<App> apps, string orderby)
        {
            apps = (orderby ?? "").ToLowerInvariant() switch
            {
                "releasedate" => apps.OrderByDescending(a => a.Released),
                "title" => apps.OrderBy(a => a.Title, StringComparer.OrdinalIgnoreCase),
                _ => apps.OrderByDescending(a => a.Released),
            };

            var feed = Feed(id, id);
            foreach (var app in apps)
            {
                var entry = new XElement(A + "entry",
                    new XElement(A + "id", app.Id),
                    new XElement(A + "title", app.Title),
                    new XElement(A + "sortTitle", app.Title));
                AddFields(entry, app);
                feed.Add(entry);
            }

            return Atom(feed);
        }

        private static void AddFields(XElement element, App app)
        {
            if (app.Released is { } released)
                element.Add(new XElement(A + "releaseDate", XmlConvert.ToString(released, XmlDateTimeSerializationMode.Utc)));
            element.Add(new XElement(A + "version", app.Version));
            element.Add(new XElement(A + "developer", app.Developer));
            element.Add(new XElement(A + "publisher", app.Developer));
            element.Add(new XElement(A + "shortDescription", Describe(app)));
            // Zune HD apps read categories/category/name, the others /title: send both.
            element.Add(new XElement(A + "categories",
                new XElement(A + "category",
                    new XElement(A + "id", app.GenreId),
                    new XElement(A + "name", app.Genre),
                    new XElement(A + "title", app.Genre))));
        }

        private static string Describe(App app) =>
            app.Description ?? $"{app.Genre} game for the Zune HD by {app.Developer}.";

        private static XElement Category(string id, string title) =>
            new(A + "entry", new XElement(A + "id", id), new XElement(A + "title", title.ToLowerInvariant()));

        private static XElement Feed(string id, string title) =>
            new(A + "feed",
                new XAttribute(XNamespace.Xmlns + "a", A),
                new XElement(A + "id", id),
                new XElement(A + "title", title),
                new XElement(A + "updated", XmlConvert.ToString(DateTime.UtcNow, XmlDateTimeSerializationMode.Utc)),
                new XElement(A + "author", new XElement(A + "name", "Wikipedia: List of Zune applications"),
                    new XElement(A + "uri", "https://en.wikipedia.org/wiki/List_of_Zune_applications")));

        private static XElement Text(string name, string value) =>
            string.IsNullOrEmpty(value) ? null : new XElement(A + name, new XAttribute("type", "text"), value);

        private ContentResult Atom(XElement element) =>
            Content(element.ToString(SaveOptions.DisableFormatting), "application/atom+xml", Encoding.UTF8);
    }
}
