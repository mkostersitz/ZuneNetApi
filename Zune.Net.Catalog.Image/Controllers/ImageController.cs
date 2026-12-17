using Microsoft.AspNetCore.Mvc;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Net.Mime;
using System.Threading.Tasks;
using Zune.DB;
using Zune.Net.Helpers;

namespace Zune.Net.Catalog.Image.Controllers
{
    [Route("/")]
    [Produces(Atom.Constants.ATOM_MIMETYPE)]
    public class ImageController(ZuneNetContext database, IdMapper idMapper) : Controller
    {
        private static readonly ConcurrentDictionary<int, JObject> DcArtistCache = new();
        private static readonly int[] CaaSupportedSizes = [250, 500, 1200];

        [HttpGet, Route("image/{id:guid}")]
        public async Task<IActionResult> Image(Guid id,
            [FromQuery] bool resize = false, [FromQuery(Name = "width")] int? requestedWidth = null,
            [FromQuery] string contentType = MediaTypeNames.Image.Jpeg,
            [FromQuery(Name = "height")] int? requestedHeight = null)
        {
            string? imageUrl = null;

            var (idA, idB, idC) = id.GetGuidParts();
            var imageEntry = await database.GetImageEntryAsync(id);

            if (imageEntry is not null)
            {
                imageUrl = imageEntry.Url;
            }
            else if (idC == 0)
            {
                var dcid = unchecked((int)idA);

                // Get or update cached artist
                if (!DcArtistCache.TryGetValue(dcid, out var dcArtist))
                {
                    // Artist not in cache
                    dcArtist = await Discogs.GetDCArtistByDCID(dcid);
                    DcArtistCache.AddOrUpdate(dcid, _ => dcArtist, (_, _) => dcArtist);
                }

                // Get URL for requested image
                var images = dcArtist.Value<JArray>("images");
                if (images != null && images.Count > idB)
                    imageUrl = images[idB].Value<string>("uri");
            }
            else
            {
                // Find nearest size supported by Cover Art Archive API
                var targetWidth = requestedWidth ?? 500;
                var width = CaaSupportedSizes.MinBy(x => Math.Abs(x - targetWidth));
                imageUrl = $"https://coverartarchive.org/release/{id}/front-{width}";
            }

			return await this.GetAndResizeImageAsync(imageUrl, resize, requestedWidth, contentType, height: requestedHeight);
        }

        // The Zune HD asks for album art by album id rather than by image id:
        // music/album/{id}/primaryImage?width=240&height=240&resize=true
        [HttpGet, Route("music/album/{id:guid}/primaryImage")]
        public Task<IActionResult> AlbumImage(Guid id,
            [FromQuery] bool resize = false, [FromQuery(Name = "width")] int? requestedWidth = null,
            [FromQuery] string contentType = MediaTypeNames.Image.Jpeg)
            => Image(id, resize, requestedWidth, contentType);

        [HttpGet, Route("music/artist/{id}/{type}")]
        public async Task<IActionResult> ArtistImage(string id, string type,
            [FromQuery] bool resize = false, [FromQuery(Name = "width")] int? requestedWidth = null,
            [FromQuery] string contentType = MediaTypeNames.Image.Jpeg)
        {
            string? imageUrl = null;

            // deviceBackgroundImage is the picture the Zune software puts behind an artist and
            // the Zune HD asks for over Wi-Fi (width=480); it is the same Discogs primary image.
            // Microsoft's old catalog ids from the user's collection have no mapping, so they
            // get 404 (no picture).
            if (type is "primaryImage" or "deviceBackgroundImage"
                && Guid.TryParse(id, out var mbid) && !ZuneCatalogIds.IsLegacyMicrosoftId(mbid))
            {
                JObject? dcArtist = null;
                try { dcArtist = await Discogs.GetDCArtistByMBID(mbid, idMapper); }
                catch (Exception) { }

                imageUrl = dcArtist?.Value<JArray>("images")?
                    .FirstOrDefault(i => i.Value<string>("type") == "primary")?
                    .Value<string>("uri");
            }

            return await this.GetAndResizeImageAsync(imageUrl, true, requestedWidth, contentType);
        }
    }
}
