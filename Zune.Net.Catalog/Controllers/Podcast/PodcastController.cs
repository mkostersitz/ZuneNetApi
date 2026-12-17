using Atom.Xml;
using Microsoft.AspNetCore.Mvc;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Flurl.Http;
using Zune.DB;
using Zune.Net.Helpers;
using Zune.Xml.Catalog;

namespace Zune.Net.Catalog.Controllers.Podcast
{
    [Route("")]
    [Produces(Atom.Constants.ATOM_MIMETYPE)]
    public class PodcastController(ZuneNetContext database) : Controller
    {
        [HttpGet, Route("podcast")]
        public async Task<IActionResult> Search([FromQuery(Name = "q")] string query,
            [FromQuery] string url)
        {
            if (url is not null)
            {
                url = FeedUrlFromQuery(Request.QueryString.Value) ?? url;
                // TODO: See https://zunepodcasts.net/
                // File() disposes the stream once the response is written, so it must not be
                // disposed here. Dead feeds (e.g. old Microsoft ones) answer 404 after 20 s
                // instead of hanging Zune for the default 100 s.
                try
                {
                    var podcastStream = await url.WithTimeout(TimeSpan.FromSeconds(20)).GetStreamAsync();
                    return File(podcastStream, "application/rss+xml");
                }
                catch (FlurlHttpException)
                {
                    return NotFound();
                }
            }

            var feed = await Listen.SearchPodcasts(query);
            foreach (var podcast in feed.Entries)
                await AddImagesToDatabase(database, podcast, this);

            return Ok(feed);
        }

        /// <summary>
        /// The feed address as Zune sent it. Zune doesn't escape the address, so a feed URL
        /// with its own query (e.g. "feed.aspx?xsl=2&web=/&page=...") arrives split into
        /// several parameters and the "url" parameter holds only the part before the first
        /// "&". Everything after "url=" is the address.
        /// </summary>
        internal static string FeedUrlFromQuery(string rawQuery)
        {
            if (string.IsNullOrEmpty(rawQuery))
                return null;
            string q = rawQuery.TrimStart('?');
            int i = q.StartsWith("url=", StringComparison.OrdinalIgnoreCase) ? 0
                : q.IndexOf("&url=", StringComparison.OrdinalIgnoreCase) is int j and >= 0 ? j + 1 : -1;
            if (i < 0)
                return null;
            string value = q[(i + 4)..];
            // An escaped address ("http%3A%2F%2F...") is unescaped; a raw one is kept as is.
            if (value.Contains("%3A", StringComparison.OrdinalIgnoreCase) && !value.Contains("://"))
                value = Uri.UnescapeDataString(value);
            return value.Length > 0 ? value : null;
        }

        /// <summary>
        /// One podcast. The id is either a Taddy id (charts, hub, categories) or a ListenNotes
        /// id written as a GUID (search). Taddy is asked first because it has no monthly quota.
        /// </summary>
        [HttpGet, Route("podcast/{id}")]
        public async Task<ActionResult<PodcastSeries>> Details(Guid id)
        {
            PodcastSeries podcast = null;
            try
            {
                podcast = await Taddy.GetPodcastByTDID(id);
            }
            catch { }

            if (podcast?.Title?.Value is null)
            {
                try
                {
                    podcast = await Listen.GetPodcast(id.ToString("N"));
                    // ListenNotes doesn't always know the feed address that Taddy has.
                    try
                    {
                        var td_pod = await Taddy.GetMinimalPodcastInfo(podcast.Title.Value);
                        podcast.FeedUrl ??= td_pod.RssUrl;
                    }
                    catch { }
                }
                catch
                {
                    return NotFound();
                }
            }

            podcast.Id = id.ToString();
            await AddImagesToDatabase(database, podcast, this);
            return podcast;
        }

        /// <summary>
        /// The podcast marketplace's front page. Zune reads it as a list of features
        /// (/feed/entry with title, content, image/id and link/type + link/target); a "podcast"
        /// link opens that podcast. See docs/protocol/podcasts.md.
        /// </summary>
        [HttpGet, Route("music/hub/podcast")]
        public async Task<ActionResult<Feed<Feature>>> Hub()
        {
            Feed<Feature> feed = new()
            {
                Id = "podcast-hub",
                Title = "Podcasts",
                Updated = DateTime.UtcNow,
                Author = new Author { Name = "Taddy", Url = "https://taddy.org" },
                Entries = new(),
            };

            // Slot 0 is the featured podcast. Zune asks podcastCollections/{link target} for
            // each of the next entries (seen in the nginx log), so those are genre collections.
            Feed<PodcastSeries> popular;
            try
            {
                popular = await Taddy.GetPopularPodcasts(limit: 1);
            }
            catch
            {
                popular = new() { Entries = new() };
            }

            if (popular.Entries is { Count: > 0 })
            {
                var podcast = popular.Entries[0];
                await AddImagesToDatabase(database, podcast, this);
                feed.Entries.Add(new Feature
                {
                    Id = podcast.Id,
                    Title = podcast.Title?.Value,
                    Content = podcast.Content?.Value,
                    SequenceNumber = feed.Entries.Count,
                    Link = new MediaLink { Type = "podcast", Target = podcast.Id },
                    Image = podcast.Images is { Count: > 0 } ? new Image { Id = podcast.Images[0].Id } : null,
                });
            }

            foreach (var genre in HubCollections)
            {
                Image image = null;
                try
                {
                    var top = await Taddy.GetPopularPodcasts(genre, 1, HubCollectionSize);
                    if (top.Entries is { Count: > 0 })
                    {
                        await AddImagesToDatabase(database, top.Entries[0], this);
                        if (top.Entries[0].Images is { Count: > 0 })
                            image = new Image { Id = top.Entries[0].Images[0].Id };
                    }
                }
                catch
                {
                }

                feed.Entries.Add(new Feature
                {
                    Id = genre,
                    Title = Taddy.Genres[genre].ToLowerInvariant(),
                    SequenceNumber = feed.Entries.Count,
                    Link = new MediaLink { Type = "podcastcollection", Target = genre },
                    Image = image,
                });
            }

            return feed;
        }

        private static readonly string[] HubCollections =
        [
            "PODCASTSERIES_TRUE_CRIME", "PODCASTSERIES_COMEDY", "PODCASTSERIES_NEWS", "PODCASTSERIES_TECHNOLOGY",
        ];

        private const int HubCollectionSize = 10;

        /// <summary>
        /// A podcast collection from the hub: the genre's most popular podcasts. A podcast id
        /// (what older hub answers linked) gives a list of just that podcast.
        /// </summary>
        [HttpGet, Route("podcastCollections/{id}")]
        public async Task<ActionResult<Feed<PodcastSeries>>> Collection(string id)
        {
            string genre = id.ToUpperInvariant();
            if (Taddy.Genres.ContainsKey(genre))
            {
                Feed<PodcastSeries> feed;
                try
                {
                    feed = await Taddy.GetPopularPodcasts(genre, 1, HubCollectionSize);
                }
                catch
                {
                    feed = new() { Title = Taddy.Genres[genre], Updated = DateTime.UtcNow, Entries = new() };
                }

                feed.Id = genre;
                feed.Title = Taddy.Genres[genre].ToLowerInvariant();
                foreach (var podcast in feed.Entries)
                    await AddImagesToDatabase(database, podcast, this);
                return feed;
            }

            if (!Guid.TryParse(id, out var podcastId))
                return NotFound();

            var details = await Details(podcastId);
            if (details.Value is not { } one)
                return NotFound();

            return new Feed<PodcastSeries>
            {
                Id = id,
                Title = one.Title?.Value,
                Updated = DateTime.UtcNow,
                Entries = new() { one },
            };
        }

        /// <summary>
        /// The top level genres. Zune shows these as the category list and asks for
        /// podcastCategories/{id} (sub-categories) and podcastCategories/{id}/podcasts.
        /// </summary>
        [HttpGet, Route("podcastCategories")]
        public Feed<Category> Categories()
        {
            Feed<Category> feed = new()
            {
                Id = "podcastCategories",
                Title = "Categories",
                Updated = DateTime.UtcNow,
            };

            foreach (var genre in Taddy.Genres.Where(g => ParentGenre(g.Key) is null).OrderBy(g => g.Value))
                feed.Entries.Add(new() { Id = genre.Key, Title = genre.Value });

            return feed;
        }

        [HttpGet, Route("podcastCategories/{id}")]
        public ActionResult<Feed<Category>> CategoryDetails(string id)
        {
            id = id.ToUpperInvariant();
            if (!Taddy.Genres.TryGetValue(id, out var title))
                return NotFound();

            Feed<Category> feed = new()
            {
                Id = id,
                Title = title,
                Updated = DateTime.UtcNow,
            };

            foreach (var genre in Taddy.Genres.Where(g => ParentGenre(g.Key) == id).OrderBy(g => g.Value))
                feed.Entries.Add(new() { Id = genre.Key, Title = genre.Value });

            return feed;
        }

        [HttpGet, Route("podcastCategories/{id}/podcasts")]
        public async Task<ActionResult<Feed<PodcastSeries>>> CategoryPodcasts(string id,
            [FromQuery] int startIndex = 0, [FromQuery] int count = 25, [FromQuery] int chunkSize = 0)
        {
            id = id.ToUpperInvariant();
            if (!Taddy.Genres.ContainsKey(id))
                return NotFound();

            int pageSize = Math.Clamp(chunkSize > 0 ? chunkSize : count, 1, 25);
            int page = startIndex / pageSize + 1;

            Feed<PodcastSeries> feed;
            try
            {
                feed = await Taddy.GetPopularPodcasts(id, page, pageSize);
            }
            catch
            {
                feed = new() { Id = id, Title = Taddy.Genres[id], Updated = DateTime.UtcNow, Entries = new() };
            }

            feed.Id = id;
            foreach (var podcast in feed.Entries)
                await AddImagesToDatabase(database, podcast, this);
            return feed;
        }

        /// <summary>The genre a sub-genre belongs to, or null for a top level genre.</summary>
        internal static string ParentGenre(string genre)
        {
            string parent = null;
            foreach (var key in Taddy.Genres.Keys)
                if (key.Length < genre.Length && genre.StartsWith(key + "_", StringComparison.Ordinal)
                    && (parent is null || key.Length > parent.Length))
                    parent = key;
            return parent;
        }

        /// <summary>
        /// Stores the podcast's artwork address under an image id that image.catalog serves,
        /// and points the image at that http address: the Zune PC can't load https images.
        /// </summary>
        [NonAction]
        internal static async Task AddImagesToDatabase(ZuneNetContext database, PodcastSeries podcast, Controller controller = null)
        {
            if (podcast is not { Images.Count: > 0 })
                return;

            // Add image ID
            var img = podcast.Images[0];
            var imgInst = img.Instances[0];
            if (string.IsNullOrEmpty(imgInst.Url))
                return;
            var imgEntry = await database.AddImageAsync(imgInst.Url);
            img.Id = imgInst.Id = imgEntry.Id;

            string culture = controller?.GetCurrentVersionAndCulture().Culture ?? "en-US";
            imgInst.Url = $"http://image.catalog.zune.net/v3.2/{culture}/image/{imgEntry.Id}";
            if (podcast.ImageUrl is not null)
                podcast.ImageUrl = imgInst.Url;
        }
    }
}
