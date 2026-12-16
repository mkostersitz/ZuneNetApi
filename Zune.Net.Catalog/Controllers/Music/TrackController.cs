using Atom.Xml;
using Flurl.Http;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using System;
using System.Threading.Tasks;
using Zune.Net.Helpers;
using Zune.Xml.Catalog;

namespace Zune.Net.Catalog.Controllers.Music
{
    [Route("/music/track/")]
    [Produces(Atom.Constants.ATOM_MIMETYPE)]
    public class TrackController : Controller
    {
        private readonly IWebHostEnvironment _env;

        public TrackController(IWebHostEnvironment env)
        {
            _env = env;
        }

        [HttpGet, Route("")]
        public ActionResult<Feed<Track>> Search()
        {
            if (!Request.Query.TryGetValue("q", out var queries) || queries.Count != 1)
                return BadRequest();

            return MusicBrainz.SearchTracks(queries[0], Request.Path);
        }

        [HttpGet, Route("{mbid}")]
        public ActionResult<Track> Details(Guid mbid)
        {
            return MusicBrainz.GetTrackByMBID(mbid);
        }

        /// <summary>
        /// A 30 second MP3 preview of the song, for the marketplace "Preview" button.
        /// Commerce asset/location points the Zune software here. The audio is Deezer's
        /// public preview, found by artist and title, and passed through over plain HTTP
        /// because Zune's player can't follow Deezer's HTTPS links.
        /// </summary>
        [HttpGet, Route("{mbid}/preview.mp3")]
        public async Task<IActionResult> Preview(Guid mbid)
        {
            var track = MusicBrainz.GetTrackByMBID(mbid);
            if (track == null)
                return NotFound();

            string url = await Deezer.FindPreviewUrl(track.PrimaryArtist?.Title, track.Title?.Value, track.Album?.Title);
            if (url == null)
                return NotFound();

            var bytes = await url.GetBytesAsync();
            return File(bytes, "audio/mpeg");
        }

        [HttpGet, Route("{mbid}/similarTracks")]
        public async Task<ActionResult<Feed<Track>>> SimilarTracks(Guid mbid)
        {
            return await LastFM.GetSimilarTracksByMBID(mbid);
        }
    }
}
