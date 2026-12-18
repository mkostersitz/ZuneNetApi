using Microsoft.AspNetCore.Mvc;
using System;

namespace Zune.Net.SocialApi.Controllers
{
    /// <summary>
    /// social.zune.net/redirect: the "more at zune.net" links in the Zune software, e.g.
    /// <c>/redirect?type=album&amp;id={id}&amp;target=web&amp;action=View</c>, opened in the default
    /// browser. The zune.net web pages are gone; catalog ids are MusicBrainz ids, so albums,
    /// artists and songs go to their MusicBrainz page instead.
    /// </summary>
    [Route("/redirect")]
    [ApiController]
    public class RedirectController : ControllerBase
    {
        [HttpGet]
        public IActionResult WebPage([FromQuery] string type, [FromQuery] string id)
        {
            string path = type?.ToLowerInvariant() switch
            {
                "album" => "release",
                "artist" => "artist",
                "track" or "song" => "recording",
                _ => null,
            };

            if (id != null && id.StartsWith("urn:uuid:", StringComparison.OrdinalIgnoreCase))
                id = id[9..];
            if (path == null || !Guid.TryParse(id, out var mbid))
                return NotFound($"No web page for this {type ?? "item"} on this Zune server.");

            return Redirect($"https://musicbrainz.org/{path}/{mbid}");
        }
    }
}
