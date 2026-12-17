using Microsoft.AspNetCore.Mvc;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading.Tasks;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Zune.DB;
using Zune.Xml.Catalog;

namespace Zune.Net.Catalog.Controllers.Apps
{
    /// <summary>
    /// The marketplace's Apps pages for the Zune HD: the 62 games and apps Microsoft released
    /// (Resources/zunehd-apps.json, from Wikipedia's "List of Zune applications", CC BY-SA).
    /// The client's data schemas are in MARKETPLACEDATA.SCHEMA.XML (ZuneHDApp, ZuneHDAppData,
    /// AppGenre, EditorialLists). An app whose package (.zcp) is in the packages folder
    /// (ZUNEHD_APPS_DIR, default /data/zunehd-apps) gets a free Purchase offer, so the app
    /// page shows Download; commerce then points the download at apps/{id}/package.zcp here.
    /// Pictures are the icons inside the packages (apps/{id}/icon), handed to the image
    /// service as image entries.
    /// Windows Phone apps (clientType=WinMobile 7.1) get empty lists. See docs/protocol/apps.md.
    /// </summary>
    [Route("")]
    public class AppsController(ZuneNetContext database) : Controller
    {
        private static readonly XNamespace A = "http://www.w3.org/2005/Atom";

        private record App(Guid Id, string Kind, string Title, string Developer, string Genre, DateTime? Released,
            string Version, string Description, string Package)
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
                (string)a["description"],
                (string)a["package"])).ToList();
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

        /// <summary>Where the .zcp packages are, named as in the "package" field of zunehd-apps.json.</summary>
        private static readonly string PackageDir =
            Environment.GetEnvironmentVariable("ZUNEHD_APPS_DIR") is { Length: > 0 } dir ? dir : "/data/zunehd-apps";

        private static string PackagePath(App app)
        {
            if (string.IsNullOrEmpty(app.Package))
                return null;
            var path = Path.Combine(PackageDir, app.Package);
            return System.IO.File.Exists(path) ? path : null;
        }

        // ---- Icons ------------------------------------------------------------------------

        private static readonly ConcurrentDictionary<Guid, (byte[] Data, string Type)> Icons = new();
        private static volatile bool _imagesRegistered;

        /// <summary>
        /// The image service fetches app icons from here over the containers' own network
        /// (service name "catalog"), like it fetches TMDB or Discogs pictures.
        /// </summary>
        private static string IconUrl(Guid appId) => $"http://catalog:8080/apps/{appId}/icon";

        /// <summary>The app's image id (the image service's id for <see cref="IconUrl"/>), or null without a package.</summary>
        private static Guid? ImageId(App app) => PackagePath(app) != null ? Zune.DB.Helpers.GenerateGuid(IconUrl(app.Id)) : null;

        /// <summary>Puts every app icon in the image table once per run, so image ids resolve.</summary>
        private async Task RegisterImagesAsync()
        {
            if (_imagesRegistered)
                return;
            foreach (var app in Apps.Where(a => PackagePath(a) != null))
                await database.AddImageAsync(IconUrl(app.Id));
            _imagesRegistered = true;
        }

        /// <summary>
        /// The app's icon: the one uncompressed square picture (PNG or JPEG, 64 to 240 pixels)
        /// that every .zcp package carries for the player's app list.
        /// </summary>
        private static (byte[] Data, string Type)? ReadIcon(App app)
        {
            if (Icons.TryGetValue(app.Id, out var cached))
                return cached;
            var path = PackagePath(app);
            if (path == null)
                return null;
            var data = System.IO.File.ReadAllBytes(path);
            byte[] png = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
            int start = IndexOf(data, png, 0), end;
            string type;
            if (start >= 0)
            {
                end = IndexOf(data, "IEND"u8.ToArray(), start);
                end = end < 0 ? -1 : end + 8;
                type = "image/png";
            }
            else
            {
                start = -1;
                for (int i = IndexOf(data, new byte[] { 0xFF, 0xD8, 0xFF }, 0); i >= 0; i = IndexOf(data, new byte[] { 0xFF, 0xD8, 0xFF }, i + 1))
                    if (data[i + 3] is 0xE0 or 0xE1 or 0xDB) { start = i; break; }
                end = start < 0 ? -1 : JpegEnd(data, start);
                type = "image/jpeg";
            }
            if (start < 0 || end < 0)
                return null;
            var icon = (data[start..end], type);
            Icons[app.Id] = icon;
            return icon;
        }

        /// <summary>
        /// Where a JPEG ends: walks its segments to the image data, then to the end marker.
        /// (Searching for the first end marker stops inside the EXIF thumbnail that some
        /// icons carry, which cut off Decoder Ring, Slider Puzzle and six others.)
        /// </summary>
        private static int JpegEnd(byte[] data, int start)
        {
            int i = start + 2;
            while (i + 3 < data.Length)
            {
                if (data[i] != 0xFF)
                    return -1;
                byte marker = data[i + 1];
                if (marker == 0xD9)
                    return i + 2;
                int length = (data[i + 2] << 8) | data[i + 3];
                if (marker != 0xDA)
                {
                    i += 2 + length;
                    continue;
                }
                // Image data: a marker is FF not followed by 00 (stuffing) or D0-D7 (restarts).
                int j = i + 2 + length;
                while (j + 1 < data.Length && !(data[j] == 0xFF && data[j + 1] != 0x00 && data[j + 1] is < 0xD0 or > 0xD7))
                    j++;
                i = j;
            }
            return -1;
        }

        private static int IndexOf(byte[] data, byte[] pattern, int from)
        {
            for (int i = Math.Max(from, 0); i <= data.Length - pattern.Length; i++)
            {
                int j = 0;
                while (j < pattern.Length && data[i + j] == pattern[j]) j++;
                if (j == pattern.Length) return i;
            }
            return -1;
        }

        [HttpGet, Route("apps/{id}/icon")]
        public IActionResult Icon(string id)
        {
            var app = Guid.TryParse(id, out var guid) ? Apps.FirstOrDefault(a => a.Id == guid) : null;
            var icon = app == null ? null : ReadIcon(app);
            return icon is { } i ? File(i.Data, i.Type) : NotFound();
        }

        /// <summary>Where the Zune software downloads an app (plain HTTP, like the song previews).</summary>
        public static string PackageUrl(Guid appId) => $"http://catalog.zune.net/v3.2/en-US/apps/{appId}/package.zcp";

        private bool IsWindowsPhone =>
            Request.Query["clientType"].ToString().StartsWith("WinMobile", StringComparison.OrdinalIgnoreCase)
            || Request.Path.Value!.Contains("WinMobile", StringComparison.OrdinalIgnoreCase);

        // ---- Hub --------------------------------------------------------------------------

        /// <summary>The Apps home page: editorial lists of games and apps.</summary>
        [HttpGet, Route("music/hub/game")]
        public async Task<IActionResult> Hub()
        {
            await RegisterImagesAsync();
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
                        ImageId(app) is { } imageId ? new XElement(A + "image", new XElement(A + "id", imageId)) : null,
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
        public async Task<IActionResult> CategoryApps(string id, [FromQuery] string orderby)
        {
            await RegisterImagesAsync();
            IEnumerable<App> apps = IsWindowsPhone ? Enumerable.Empty<App>()
                : id.Equals("apps.games", StringComparison.OrdinalIgnoreCase) ? Apps.Where(a => a.Kind == "game")
                : Apps.Where(a => a.GenreId.Equals(id, StringComparison.OrdinalIgnoreCase));
            return List(id, apps, orderby);
        }

        // ---- Lists, search, details -------------------------------------------------------

        /// <summary>All apps (with orderby), or a search (q=).</summary>
        [HttpGet, Route("apps")]
        public async Task<IActionResult> AllApps([FromQuery(Name = "q")] string query, [FromQuery] string orderby)
        {
            await RegisterImagesAsync();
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
        [HttpGet, Route("apps/{id}"), Route("apps/{id}/latest")]
        public async Task<IActionResult> Details(string id)
        {
            await RegisterImagesAsync();
            var app = Guid.TryParse(id, out var guid) ? Apps.FirstOrDefault(a => a.Id == guid) : null;
            if (app == null)
                return NotFound();

            var feed = Feed(app.Id.ToString(), app.Title);
            feed.Add(new XElement(A + "sortTitle", app.Title));
            AddFields(feed, app);
            if (ImageId(app) is { } imageId)
                feed.Add(new XElement(A + "screenshots",
                    new XElement(A + "screenshot", new XElement(A + "id", imageId))));
            feed.Add(Text("content", Describe(app)));
            feed.Add(new XElement(A + "copyright", $"© {app.Developer}"));
            var entry = new XElement(A + "entry",
                new XElement(A + "id", app.Id),
                new XElement(A + "version", app.Version));
            if (PackagePath(app) != null)
                entry.Add(new XElement(A + "url", PackageUrl(app.Id)));
            feed.Add(entry);
            return Atom(feed);
        }

        /// <summary>
        /// The app's package, where commerce asset/location sends the Zune software after the
        /// (free) purchase. The software saves it in its Applications folder and syncs it to
        /// the Zune HD.
        /// </summary>
        [HttpGet, HttpHead, Route("apps/{id}/package.zcp")]
        public IActionResult Package(string id)
        {
            var app = Guid.TryParse(id, out var guid) ? Apps.FirstOrDefault(a => a.Id == guid) : null;
            var path = app == null ? null : PackagePath(app);
            if (path == null)
                return NotFound();
            return PhysicalFile(path, "application/x-ms-zcp", app.Package, enableRangeProcessing: true);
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
            if (ImageId(app) is { } imageId)
                element.Add(new XElement(A + "image", new XElement(A + "id", imageId)));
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
            if (PackagePath(app) != null)
                element.Add(Offers(app));
        }

        /// <summary>
        /// A free Purchase offer for the Zune HD (the client reads offers/offer with the right
        /// fields; clientType "Zune 3.0" is its Zune device type, and a Purchase right for it
        /// is what makes the app page show Download). All Zune HD apps were free.
        /// </summary>
        private static XElement Offers(App app) =>
            new(A + "offers",
                new XElement(A + "offer",
                    new XElement(A + "offerId", MediaOffers.Encode(app.Id, MediaOfferKind.AppPurchase)),
                    new XElement(A + "mediaInstanceId", MediaOffers.Encode(app.Id, MediaOfferKind.AppInstance)),
                    new XElement(A + "clientTypes", new XElement(A + "clientType", "Zune 3.0")),
                    new XElement(A + "paymentTypes", new XElement(A + "paymentType", "Microsoft Points")),
                    new XElement(A + "price", "0"),
                    new XElement(A + "displayPrice", "Free"),
                    new XElement(A + "priceCurrencyCode", MediaOffers.PointsCurrency),
                    new XElement(A + "licenseRight", "Purchase")));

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
