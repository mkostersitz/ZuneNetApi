using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Zune.Net.Tiles.Controllers
{
    [Route("/tiles/{typeStr}/{zuneTag}")]
    [ApiController]
    public class TilesController : ControllerBase
    {
        private readonly IWebHostEnvironment _env;

        enum TileType : byte
        {
            Background,
            Avatar
        }

        public TilesController(IWebHostEnvironment env)
        {
            _env = env;
        }

        [HttpGet, HttpPost]
        public ActionResult GetTile(string typeStr, string zuneTag)
        {
            if (!Enum.TryParse(typeStr, true, out TileType type))
                return NotFound();

            // Perform some validation to prevent attacks
            if (zuneTag.Contains(Path.DirectorySeparatorChar))
                return BadRequest();
            if (Path.GetExtension(zuneTag) != ".jpg")
                zuneTag += ".jpg";

            string path = Path.Combine(_env.ContentRootPath, "Assets", type.ToString(), zuneTag);
            if (Request.Method == "GET")
            {
                if (System.IO.File.Exists(path))
                    return PhysicalFile(path, "image/jpeg");

                // No picture of its own (members without one are sent to default.jpg):
                // answer with a stock Zune picture instead of a 404.
                var (fallback, contentType) = type == TileType.Avatar
                    ? ("USERTILE-ART-64X64-10.PNG", "image/png")
                    : ("USERBACKGROUND-ART-536X196-10.JPG", "image/jpeg");
                string fallbackPath = Path.Combine(_env.ContentRootPath, "Assets", type.ToString(), fallback);
                return System.IO.File.Exists(fallbackPath)
                    ? PhysicalFile(fallbackPath, contentType)
                    : NotFound();
            }
            else if (Request.Method == "POST")
            {
                throw new NotImplementedException();
            }

            return BadRequest();
        }
    }
}
