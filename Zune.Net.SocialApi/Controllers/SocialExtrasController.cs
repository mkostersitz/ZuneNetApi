using Microsoft.AspNetCore.Mvc;
using System;
using System.Text;

namespace Zune.SocialApi.Controllers
{
    /// <summary>
    /// socialapi.zune.net endpoints the Zune software asks for that have no data on this
    /// server yet: suggested people (members/{id}/recommendations/users) and an artist's
    /// top listeners (music/artist/{id}/toplisteners). Both return an empty Atom feed so
    /// the client shows an empty list instead of an error.
    /// </summary>
    [ApiController]
    public class SocialExtrasController : ControllerBase
    {
        [HttpGet("/{locale}/members/{id}/recommendations/users")]
        [HttpGet("/members/{id}/recommendations/users")]
        public IActionResult RecommendedUsers() => Empty("users");

        [HttpGet("/{locale}/music/artist/{id}/toplisteners")]
        [HttpGet("/music/artist/{id}/toplisteners")]
        public IActionResult TopListeners() => Empty("toplisteners");

        private IActionResult Empty(string title) => Content(
            "<?xml version=\"1.0\" encoding=\"utf-8\"?><a:feed xmlns:a=\"http://www.w3.org/2005/Atom\">" +
            $"<a:title type=\"text\">{title}</a:title><a:updated>{DateTime.UtcNow:o}</a:updated></a:feed>",
            "application/atom+xml; charset=utf-8", Encoding.UTF8);
    }
}
