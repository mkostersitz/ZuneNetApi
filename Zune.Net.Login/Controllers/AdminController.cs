using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Zune.DB;
using Zune.Net.Login.Sts;

namespace Zune.Net.Login.Controllers
{
    /// <summary>
    /// Manages local sign-in accounts over HTTP, for tools such as the Zune Modding Helper
    /// that can't run <c>docker compose exec login dotnet Zune.Net.Login.dll account ...</c>.
    /// </summary>
    /// <remarks>
    /// Off unless the <c>ZUNE_ADMIN_KEY</c> setting (environment variable) is set: without it
    /// every route answers 404. Callers send the key in the <c>X-Zune-Admin-Key</c> header.
    /// </remarks>
    [Route("/admin/accounts")]
    [ApiController]
    public class AdminController : Controller
    {
        public const string KeySetting = "ZUNE_ADMIN_KEY";
        public const string KeyHeader = "X-Zune-Admin-Key";

        private readonly ZuneNetContext _db;
        private readonly IConfiguration _config;
        private readonly ILogger<AdminController> _log;

        public AdminController(ZuneNetContext db, IConfiguration config, ILogger<AdminController> log)
        {
            _db = db;
            _config = config;
            _log = log;
        }

        public record AccountInfo(string UserName, string? ZuneTag);
        public record NewAccount(string? UserName, string? ZuneTag, string? Password);
        public record NewPassword(string? Password);

        public override async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
        {
            string? expected = _config[KeySetting];
            if (string.IsNullOrEmpty(expected))
            {
                context.Result = NotFound();
                return;
            }

            string supplied = Request.Headers[KeyHeader].FirstOrDefault() ?? string.Empty;
            if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(supplied), Encoding.UTF8.GetBytes(expected)))
            {
                _log.LogWarning("Rejected admin request from {Remote}: wrong or missing {Header}",
                    HttpContext.Connection.RemoteIpAddress, KeyHeader);
                context.Result = Unauthorized(new { error = "Wrong or missing admin key." });
                return;
            }

            await next();
        }

        [HttpGet]
        public async Task<ActionResult<AccountInfo[]>> List()
        {
            var accounts = await _db.ListLocalAccountsAsync();
            var result = new AccountInfo[accounts.Count];
            for (int i = 0; i < accounts.Count; i++)
            {
                var member = await _db.GetAsync(Zune.DB.Models.Member.GetGuidFromUserName(accounts[i].UserName));
                result[i] = new AccountInfo(accounts[i].UserName, member?.ZuneTag);
            }
            return result;
        }

        [HttpPost]
        public async Task<IActionResult> Create([FromBody] NewAccount body)
        {
            if (LocalAccounts.Validate(body.UserName, body.ZuneTag ?? string.Empty, body.Password) is { } problem)
                return BadRequest(new { error = problem });

            var result = await LocalAccounts.CreateAsync(_db, body.UserName!, body.ZuneTag!, body.Password!);
            if (result == LocalAccounts.CreateResult.AlreadyExists)
                return Conflict(new { error = $"An account named {ZuneNetContext.NormalizeUserName(body.UserName!)} already exists." });

            string userName = ZuneNetContext.NormalizeUserName(body.UserName!);
            _log.LogInformation("Created local account {UserName} ({ZuneTag}) via admin endpoint", userName, body.ZuneTag);
            return StatusCode(StatusCodes.Status201Created, new AccountInfo(userName, body.ZuneTag));
        }

        [HttpPut("{userName}/password")]
        public async Task<IActionResult> SetPassword(string userName, [FromBody] NewPassword body)
        {
            if (LocalAccounts.Validate(userName, null, body.Password) is { } problem)
                return BadRequest(new { error = problem });

            if (!await LocalAccounts.SetPasswordAsync(_db, userName, body.Password!))
                return NotFound(new { error = $"No account named {ZuneNetContext.NormalizeUserName(userName)}." });

            _log.LogInformation("Changed password for {UserName} via admin endpoint", ZuneNetContext.NormalizeUserName(userName));
            return NoContent();
        }
    }
}
