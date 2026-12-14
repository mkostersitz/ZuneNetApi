using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.XPath;
using Zune.DB;
using Zune.Net.Login.Sts;

namespace Zune.Net.Login.Controllers
{
    [ApiController]
    public class RstController : ControllerBase
    {
        const string MSNMSGR_ESCARGOT_CHAT = "msnmsgr.escargot.chat";
        const string LOGIN_LIVE_COM = "login.live.com";
        const string CREDPROP_XPATH = "//psf:credProperty[@Name=\"{0}\"]";
        const string USER_HEADER = "X-User";
        const string TOKEN_HEADER = "X-Token";

        private readonly ZuneNetContext _database;
        private readonly ILogger<RstController> _logger;
        private readonly IConfiguration _config;
        private readonly LocalTokenService _sts;

        public RstController(ZuneNetContext database, ILogger<RstController> logger, IConfiguration config, LocalTokenService sts)
        {
            _database = database;
            _logger = logger;
            _config = config;
            _sts = sts;
        }

        [HttpPost, Route("/NotRST.srf")]
        public async Task NotRST2()
        {
            // Escargot authenticates the credentials in X-User/X-Password and returns
            // X-Token on success (HTTP 200 either way). Require exactly one user name so
            // that the name we store is the exact name Escargot authenticated.
            if (!Request.Headers.TryGetValue(USER_HEADER, out var userNames)
                || userNames.Count != 1
                || string.IsNullOrWhiteSpace(userNames[0])
                || userNames[0]!.Contains(','))
            {
                Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }
            string userName = userNames[0]!.Trim();

            using var response = await ForwardRequest(MSNMSGR_ESCARGOT_CHAT);
            if (response == null)
                return;

            if (response.IsSuccessStatusCode
                && response.Headers.TryGetValues(TOKEN_HEADER, out var tokens)
                && tokens.FirstOrDefault() is { Length: > 0 } token)
            {
                await _database.AddToken(token, userName);
            }
            else
            {
                _logger.LogWarning("Escargot login failed for {User} (HTTP {Status}, no {Header})",
                    userName, (int)response.StatusCode, TOKEN_HEADER);
            }
        }

        [HttpPost, Route("/RST2.srf"), Route("/RST.srf")]
        public async Task RST2()
        {
            // Microsoft no longer accepts the legacy IDCRL protocol, so by default this
            // server is the token service. Set Login__Mode=Proxy to forward to
            // login.live.com instead (useful only for capturing reference traffic).
            // Only the Zune software's requests are answered locally. Everything else that
            // reaches login.live.com here (Windows' own Microsoft account sign-in, Office,
            // Store...) is passed through to Microsoft unchanged.
            Request.EnableBuffering();
            string requestXml;
            using (var reader = new StreamReader(Request.Body, leaveOpen: true))
                requestXml = await reader.ReadToEndAsync(HttpContext.RequestAborted);
            Request.Body.Position = 0;

            bool proxyAll = string.Equals(_config.GetValue("Login:Mode", "Local"), "Proxy", StringComparison.OrdinalIgnoreCase);
            if (!proxyAll && IsZuneRequest(requestXml))
            {
                var result = await _sts.HandleAsync(requestXml, HttpContext.Connection.RemoteIpAddress?.ToString());

                Response.StatusCode = result.StatusCode;
                if (result.Body.Length > 0)
                {
                    Response.ContentType = "text/xml; charset=utf-8";
                    await Response.WriteAsync(result.Body, HttpContext.RequestAborted);
                }
                return;
            }

            if (proxyAll)
            {
                // Legacy mode: Zune signs in at Microsoft and we remember its token.
                await ProxyRST2();
                return;
            }

            // Someone else's Microsoft account sign-in: forward it untouched and keep
            // nothing from the reply.
            _logger.LogInformation("RST2 from {Agent} is not from Zune; passing it through to {Host}",
                Request.Headers.UserAgent.ToString(), LOGIN_LIVE_COM);
            using var passthrough = await ForwardRequest(LOGIN_LIVE_COM);
        }

        /// <summary>The Zune software's IDCRL HostingApp id, sent in every RST2 request.</summary>
        const string ZUNE_HOSTING_APP = "3650DDED-E884-4C73-8662-CE3A557F1582";

        [NonAction]
        public bool IsZuneRequest(string requestXml) =>
            requestXml.Contains(ZUNE_HOSTING_APP, StringComparison.OrdinalIgnoreCase)
            || Request.Headers.UserAgent.ToString().Contains("Zune.exe", StringComparison.OrdinalIgnoreCase)
            || string.Equals(_config.GetValue<string>("Login:LocalFor"), "All", StringComparison.OrdinalIgnoreCase);

        [NonAction]
        public async Task ProxyRST2()
        {
            using var response = await ForwardRequest(LOGIN_LIVE_COM);
            if (response == null)
                return;

            // The response has already been sent to the client; from here on we only
            // record the token and diagnose failures, so never let parsing throw.
            string xml = await response.Content.ReadAsStringAsync();
            XPathNavigator nav;
            try
            {
                nav = new XPathDocument(new StringReader(xml)).CreateNavigator();
            }
            catch (XmlException ex)
            {
                _logger.LogWarning(ex, "RST2 upstream returned non-XML (HTTP {Status}, {Type})",
                    (int)response.StatusCode, response.Content.Headers.ContentType);
                return;
            }

            XmlNamespaceManager ns = new(nav.NameTable);
            ns.AddNamespace("psf", "http://schemas.microsoft.com/Passport/SoapServices/SOAPFault");
            ns.AddNamespace("wsse", "http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-wssecurity-secext-1.0.xsd");

            string? token = nav.SelectSingleNode("//wsse:BinarySecurityToken[@Id=\"Compact1\"]", ns)?.Value;
            string? userName = nav.SelectSingleNode(string.Format(CREDPROP_XPATH, "AuthMembername"), ns)?.Value;

            if (!string.IsNullOrEmpty(token) && !string.IsNullOrEmpty(userName))
            {
                await _database.AddToken(token, userName);
                return;
            }

            // Surface why login.live.com refused, e.g. 0x80048821 (bad credentials) or
            // 0x800488FE / strong-auth required (2FA account without an app password).
            string? reqStatus = nav.SelectSingleNode("//psf:reqstatus", ns)?.Value;
            string? errorCode = nav.SelectSingleNode("//psf:error/psf:value", ns)?.Value
                ?? nav.SelectSingleNode("//psf:errorstatus", ns)?.Value;
            string? faultReason = nav.SelectSingleNode("//*[local-name()='Fault']//*[local-name()='Text' or local-name()='faultstring']")?.Value;
            _logger.LogWarning(
                "RST2 login produced no token (HTTP {Status}, reqstatus {ReqStatus}, error {Error}, fault {Fault}, hasToken {HasToken}, hasUser {HasUser})",
                (int)response.StatusCode, reqStatus, errorCode, faultReason?.Trim(),
                !string.IsNullOrEmpty(token), !string.IsNullOrEmpty(userName));
        }

        [NonAction]
        public Task<HttpResponseMessage?> ForwardRequest(string destHost) =>
            UpstreamProxy.ForwardAsync(HttpContext, destHost, _logger);
    }
}
