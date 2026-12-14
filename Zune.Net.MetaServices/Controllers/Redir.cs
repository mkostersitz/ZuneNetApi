using Microsoft.AspNetCore.Mvc;

namespace Zune.Net.MetaServices.Controllers
{
    /// <summary>
    /// redir.metaservices.microsoft.com, the lookup the Zune software does before
    /// "Find Album Info". Microsoft still answers /redir/ZuneFAI/?apiVersion=1.0 with a
    /// 302 to fai.music.metaservices.microsoft.com/ZuneAPI/EndPoints.aspx, but that host
    /// no longer exists. Send the client to the same path on this server instead
    /// (served by <see cref="ZuneApi"/>), keeping the host it already reached.
    /// </summary>
    [ApiController]
    [Route("/redir/")]
    public class Redir : ControllerBase
    {
        [HttpGet, Route("ZuneFAI")]  // also matches ZuneFAI/ (routing ignores the trailing slash)
        public IActionResult ZuneFai([FromQuery] string? apiVersion)
        {
            string query = string.IsNullOrEmpty(apiVersion)
                ? string.Empty
                : "?apiVersion=" + System.Uri.EscapeDataString(apiVersion);
            return Redirect($"{Request.Scheme}://{Request.Host}/ZuneAPI/EndPoints.aspx{query}");
        }
    }
}
