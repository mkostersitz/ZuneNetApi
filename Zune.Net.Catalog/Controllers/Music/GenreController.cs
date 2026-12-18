using Atom.Xml;
using Microsoft.AspNetCore.Mvc;
using System;
using System.Linq;
using System.Threading.Tasks;
using Zune.DB;
using Zune.Net.Helpers;
using Zune.Xml.Catalog;

namespace Zune.Net.Catalog.Controllers.Music
{
    [Route("/music/genre/")]
    [Produces(Atom.Constants.ATOM_MIMETYPE)]
    public class GenreController(ZuneNetContext database) : Controller
    {

        [HttpGet, Route("")]
        public ActionResult<Feed<Genre>> Genres()
        {
            return MusicBrainz.GetGenres(Request.Path);
        }

        [HttpGet, Route("{id}")]
        public ActionResult<Genre> Details(string id)
        {
            if (Guid.TryParse(id, out Guid mbid))
                return MusicBrainz.GetGenreByMBID(mbid);
            return MusicBrainz.GetGenreByZID(id);
        }

        [HttpGet, Route("{id}/albums")]
        public ActionResult<Feed<Album>> Albums(string id)
        {
            if (Guid.TryParse(id, out Guid mbid))
                return MusicBrainz.GetGenreAlbumsByMBID(mbid, Request.Path);
            return MusicBrainz.GetGenreAlbumsByZID(id, Request.Path);
        }

        // Not actually used by Zune, but hey, might as well
        [HttpGet, Route("{id}/tracks")]
        public ActionResult<Feed<Track>> Tracks(string id)
        {
            if (Guid.TryParse(id, out Guid mbid))
                return MusicBrainz.GetGenreTracksByMBID(mbid, Request.Path);
            return MusicBrainz.GetGenreTracksByZID(id, Request.Path);
        }

        [HttpGet, Route("{id}/artists")]
        public async Task<ActionResult<Feed<Artist>>> Artists(string id)
        {
            var feed = Guid.TryParse(id, out Guid mbid)
                ? MusicBrainz.GetGenreArtistsByMBID(mbid, Request.Path)
                : MusicBrainz.GetGenreArtistsByZID(id, Request.Path);
            await AddArtistPicturesAsync(feed);
            return feed;
        }

        /// <summary>
        /// The artist tiles show each entry's imageId. MusicBrainz has no pictures, and
        /// looking each one up here would hold the list for seconds, so every artist gets an
        /// image entry pointing at this service's music/artist/{id}/picture, which finds the
        /// picture (Deezer, by name) only when image.catalog asks for that tile.
        /// </summary>
        private async Task AddArtistPicturesAsync(Feed<Artist> feed)
        {
            foreach (var artist in feed.Entries)
            {
                string name = artist.Title?.Value;
                if (string.IsNullOrWhiteSpace(name) || artist.ImageId != Guid.Empty)
                    continue;
                artist.ImageId = (await database.AddImageAsync(ArtistController.PictureUrl(artist.Id, name))).Id;
            }
        }
    }
}
