using Atom.Xml;
using Flurl.Http;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.AspNetCore.Http;
using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Zune.DB;
using Zune.DB.Models;
using Zune.Net.Catalog.Library;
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

        /// <summary>
        /// A bought song. Commerce asset/location points the Zune software here after
        /// billing/purchaseasset. In order: the member's own copy from their linked OneDrive
        /// (when the URL carries a valid member signature, see LinkedMedia), the server
        /// owner's copy from the music library (MusicLibrary), else the 30 second preview.
        /// Songs are matched by artist and title.
        /// </summary>
        [HttpGet, HttpHead, Route("{mbid}/song.mp3")]
        public async Task<IActionResult> Song(Guid mbid, [FromQuery] string member, [FromQuery] string sig,
            [FromServices] ILogger<TrackController> logger, [FromServices] ZuneNetContext database)
        {
            MusicLibrary.Logger ??= logger;
            var track = MusicBrainz.GetTrackByMBID(mbid);
            if (track == null)
                return NotFound();

            string artist = track.PrimaryArtist?.Title, title = track.Title?.Value, album = track.Album?.Title;
            var duration = (TimeSpan)track.Duration;

            if (member != null && Guid.TryParse(member, out var memberId))
            {
                if (!LinkedMedia.Verify(memberId, mbid, sig))
                    logger.LogWarning("song {Track}: bad member signature, not looking in linked libraries", mbid);
                else if (await database.FindOneDriveSongAsync(memberId, artist, title, album, duration) is { } item)
                {
                    try
                    {
                        string url = await LinkedMedia.GetOneDriveDownloadUrlAsync(item.UserName, item.ItemId, HttpContext.RequestAborted);
                        if (url != null)
                        {
                            logger.LogInformation("song {Track} ({Artist} - {Title}) from {User}'s OneDrive: {Name}",
                                mbid, artist, title, item.UserName, item.Name);
                            return await ProxyAsync(url, OneDriveItem.AudioContentType(item.Extension) ?? "audio/mpeg");
                        }
                        logger.LogWarning("song {Track}: OneDrive file {Name} has no download link", mbid, item.Name);
                    }
                    catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
                    {
                        logger.LogWarning(ex, "song {Track}: OneDrive download link failed; trying the music library", mbid);
                    }
                }
            }

            var entry = MusicLibrary.Find(artist, title, album, duration);
            if (entry != null)
            {
                logger.LogInformation("song {Track} ({Artist} - {Title}) is {Path}", mbid, artist, title, entry.Path);
                return PhysicalFile(entry.Path, entry.ContentType, enableRangeProcessing: true);
            }

            logger.LogWarning("song {Track} ({Artist} - {Title}, {Album}) is not in the music library; sending the preview",
                mbid, artist, title, album);
            return await Preview(mbid);
        }

        static readonly HttpClient s_proxy = new() { Timeout = Timeout.InfiniteTimeSpan };

        /// <summary>
        /// Streams a file from a pre-authenticated https URL to the Zune software over this
        /// plain http response, passing byte ranges through so downloads can resume.
        /// </summary>
        async Task<IActionResult> ProxyAsync(string url, string contentType)
        {
            using var request = new HttpRequestMessage(HttpMethods.IsHead(Request.Method) ? HttpMethod.Head : HttpMethod.Get, url);
            if (Request.Headers.Range.Count > 0)
                request.Headers.TryAddWithoutValidation("Range", Request.Headers.Range.ToString());
            var response = await s_proxy.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, HttpContext.RequestAborted);
            Response.RegisterForDispose(response);
            Response.StatusCode = (int)response.StatusCode;
            Response.ContentType = contentType;
            Response.Headers.AcceptRanges = "bytes";
            if (response.Content.Headers.ContentLength is { } length)
                Response.ContentLength = length;
            if (response.Content.Headers.ContentRange is { } range)
                Response.Headers.ContentRange = range.ToString();
            if (!HttpMethods.IsHead(Request.Method) && response.IsSuccessStatusCode)
                await response.Content.CopyToAsync(Response.Body, HttpContext.RequestAborted);
            return new EmptyResult();
        }

        [HttpGet, Route("{mbid}/similarTracks")]
        public async Task<ActionResult<Feed<Track>>> SimilarTracks(Guid mbid)
        {
            return await LastFM.GetSimilarTracksByMBID(mbid);
        }
    }
}
