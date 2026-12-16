using Atom.Xml;
using Microsoft.AspNetCore.Mvc;
using System;
using System.Linq;
using System.Threading.Tasks;
using Zune.Net.Helpers;
using Zune.Xml.Catalog;

namespace Zune.Net.Catalog.Controllers.Music
{
    /// <summary>
    /// Search-as-you-type hints. The Zune software sends each keystroke of the search box, and
    /// of the artist box on the Picks tab (Smart DJ), as
    /// <c>GET /v3.2/{locale}/?prefix=Kis&amp;includeZuneRadioArtists=true&amp;clientType=PC/Windows</c>
    /// (ZuneShell CatalogPrefixSearchQueryHelper). The general search box sends
    /// includeArtists/includeAlbums/includeTracks/... instead of includeZuneRadioArtists.
    /// The client only reads each entry's title (ZuneUI.SearchHintHelper), plus the id when an
    /// artist is picked. Startup rewrites "/?prefix=" here, because "/" is the landing page.
    /// See docs/protocol/catalog-artist.md.
    /// </summary>
    [Produces(Atom.Constants.ATOM_MIMETYPE)]
    public class PrefixSearchController : Controller
    {
        internal const string RewrittenPath = "/music/prefixsearch";
        private const int MaxHints = 10;

        [HttpGet, Route(RewrittenPath)]
        public async Task<ActionResult<Feed<Artist>>> PrefixSearch([FromQuery] string prefix)
        {
            var updated = DateTime.Now;
            Feed<Artist> feed = new()
            {
                Id = "prefixsearch",
                Title = "prefixsearch",
                Links = { new("/?prefix=" + Uri.EscapeDataString(prefix ?? "")) },
                Updated = updated,
            };

            prefix = prefix?.Trim();
            if (string.IsNullOrEmpty(prefix))
                return feed;

            try
            {
                // Lucene query: the name or an alias starts with what was typed so far.
                var escaped = EscapeLucene(prefix.ToLowerInvariant());
                var query = $"artist:{escaped}* OR alias:{escaped}* OR artist:\"{prefix.Replace("\"", "")}\"";
                var results = await MusicBrainz._query.FindArtistsAsync(query, limit: MaxHints);
                feed.Entries = results.Results
                    .Select(r => MusicBrainz.MBArtistToArtist(r.Item, updated: updated))
                    .ToList();
            }
            catch (Exception)
            {
                // A hint list that can't be filled is just empty: never an error for the search box.
            }

            return feed;
        }

        private static string EscapeLucene(string s)
        {
            const string special = "+-&|!(){}[]^\"~*?:\\/ ";
            var sb = new System.Text.StringBuilder(s.Length * 2);
            foreach (var c in s)
            {
                if (special.IndexOf(c) >= 0) sb.Append('\\');
                sb.Append(c);
            }
            return sb.ToString();
        }
    }
}
