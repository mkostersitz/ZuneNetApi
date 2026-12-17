using Atom.Xml;
using Microsoft.AspNetCore.Mvc;
using System;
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
                await AddImagesToDatabase(database, podcast);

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

        [HttpGet, Route("podcast/{lnid}")]
        public async Task<PodcastSeries> Details(Guid lnid)
        {
            var podcast = await Listen.GetPodcast(lnid.ToString("N"));
            
            // Search on Taddy for RSS URL
            var td_pod = await Taddy.GetMinimalPodcastInfo(podcast.Title.Value);
            podcast.Id = td_pod.Id.ToString();
            podcast.FeedUrl = td_pod.RssUrl;
            
            await AddImagesToDatabase(database, podcast);
            return podcast;
        }

        [HttpGet, Route("podcastCategories")]
        public Feed<Category> Categories()
        {
            // TODO: Narrow the categories down to a few, not 110
            Feed<Category> feed = new();

            foreach (var genre in Taddy.Genres)
                feed.Entries.Add(new()
                {
                    Id = genre.Key,
                    Title = genre.Value
                });

            return feed;
        }

        [NonAction]
        internal static async Task AddImagesToDatabase(ZuneNetContext database, PodcastSeries podcast)
        {
            if (podcast is not { Images.Count: > 0 })
                return;

            // Add image ID
            var img = podcast.Images[0];
            var imgInst = img.Instances[0];
            var imgEntry = await database.AddImageAsync(imgInst.Url);
            img.Id = imgInst.Id = imgEntry.Id;
        }
    }
}
