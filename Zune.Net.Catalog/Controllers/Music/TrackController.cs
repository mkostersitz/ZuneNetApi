using Atom.Xml;
using Flurl.Http;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using System;
using System.Threading.Tasks;
using Zune.Net.Catalog.Library;
using Microsoft.AspNetCore.Http;
using Zune.Net.Helpers;
using Zune.Net.Music;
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

        /// <summary>
        /// A bought song: the server owner's own copy from the music library (see
        /// MusicLibrary), matched by artist and title. Commerce asset/location points the
        /// Zune software here after billing/purchaseasset. Songs the library doesn't have
        /// download as the 30 second preview.
        /// </summary>
        [HttpGet, HttpHead, Route("{mbid}/song.mp3")]
        public async Task<IActionResult> Song(Guid mbid, [FromServices] ILogger<TrackController> logger, [FromQuery] string od = null)
        {
            MusicLibrary.Logger ??= logger;
            var track = MusicBrainz.GetTrackByMBID(mbid);
            if (track == null)
                return NotFound();

            var entry = MusicLibrary.Find(track.PrimaryArtist?.Title, track.Title?.Value, track.Album?.Title,
                (TimeSpan)track.Duration);
            if (entry != null)
            {
                logger.LogInformation("song {Track} ({Artist} - {Title}) is {Path}", mbid,
                    track.PrimaryArtist?.Title, track.Title?.Value, entry.Path);
                return PhysicalFile(entry.Path, entry.ContentType, enableRangeProcessing: true);
            }

            // od: a ticket from commerce for the buyer's linked OneDrive (Linked Accounts).
            if (!string.IsNullOrEmpty(od))
            {
                try
                {
                    var remote = await FederationMusicClient.OpenDownloadAsync(od, mbid, track.PrimaryArtist?.Title,
                        track.Title?.Value, track.Album?.Title, (TimeSpan)track.Duration, Request.Headers.Range, HttpContext.RequestAborted);
                    if (remote != null)
                    {
                        logger.LogInformation("song {Track} ({Artist} - {Title}) streams from the buyer's OneDrive", mbid,
                            track.PrimaryArtist?.Title, track.Title?.Value);
                        HttpContext.Response.RegisterForDispose(remote);
                        Response.StatusCode = (int)remote.StatusCode;
                        Response.Headers.AcceptRanges = "bytes";
                        if (remote.Content.Headers.ContentRange is { } range)
                            Response.Headers.ContentRange = range.ToString();
                        if (remote.Content.Headers.ContentLength is long length)
                            Response.ContentLength = length;
                        Response.ContentType = remote.Content.Headers.ContentType?.ToString() ?? "audio/mpeg";
                        if (HttpMethods.IsHead(Request.Method))
                            return new EmptyResult();
                        await using var body = await remote.Content.ReadAsStreamAsync(HttpContext.RequestAborted);
                        await body.CopyToAsync(Response.Body, HttpContext.RequestAborted);
                        return new EmptyResult();
                    }
                }
                catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or OperationCanceledException)
                {
                    logger.LogWarning(ex, "song {Track}: the OneDrive copy couldn't be opened", mbid);
                }
            }

            logger.LogWarning("song {Track} ({Artist} - {Title}, {Album}) is not in the music library; sending the preview",
                mbid, track.PrimaryArtist?.Title, track.Title?.Value, track.Album?.Title);
            return await Preview(mbid);
        }

        [HttpGet, Route("{mbid}/similarTracks")]
        public async Task<ActionResult<Feed<Track>>> SimilarTracks(Guid mbid)
        {
            return await LastFM.GetSimilarTracksByMBID(mbid);
        }
    }
}
