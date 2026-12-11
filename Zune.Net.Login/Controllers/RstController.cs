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

        // Hop-by-hop headers (RFC 9110 §7.6.1) plus headers that HttpClient/Kestrel
        // must compute themselves. These must never be forwarded by a proxy.
        static readonly HashSet<string> s_excludedHeaders = new(StringComparer.OrdinalIgnoreCase)
        {
            "Connection", "Keep-Alive", "Proxy-Connection", "Proxy-Authenticate", "Proxy-Authorization",
            "TE", "Trailer", "Transfer-Encoding", "Upgrade", "Host", "Content-Length",
            // We decompress upstream responses ourselves so we can parse them,
            // so the client must not be told the body is compressed.
            "Accept-Encoding", "Content-Encoding",
        };

        // One shared client: creating one per request exhausts sockets.
        static readonly HttpClient s_client = new(new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            AllowAutoRedirect = false,
            UseCookies = false,
        });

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
            if (!string.Equals(_config.GetValue("Login:Mode", "Local"), "Proxy", StringComparison.OrdinalIgnoreCase))
            {
                using var reader = new StreamReader(Request.Body);
                string requestXml = await reader.ReadToEndAsync(HttpContext.RequestAborted);
                var result = await _sts.HandleAsync(requestXml, HttpContext.Connection.RemoteIpAddress?.ToString());

                Response.StatusCode = result.StatusCode;
                if (result.Body.Length > 0)
                {
                    Response.ContentType = Request.ContentType?.StartsWith("text/xml", StringComparison.OrdinalIgnoreCase) == true
                        ? "text/xml; charset=utf-8"
                        : "application/soap+xml; charset=utf-8";
                    await Response.WriteAsync(result.Body, HttpContext.RequestAborted);
                }
                return;
            }

            await ProxyRST2();
        }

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

        /// <summary>
        /// Forwards the current request to <paramref name="destHost"/> and copies the
        /// upstream response back to the client. Returns the buffered upstream response,
        /// or null if the upstream could not be reached (a 502 has then been sent).
        /// </summary>
        [NonAction]
        public async Task<HttpResponseMessage?> ForwardRequest(string destHost)
        {
            string destUri = $"https://{destHost}{Request.Path}{Request.QueryString}";

            // Buffer the body so the upstream gets a real Content-Length instead of a
            // chunked request, which login.live.com does not accept for SOAP.
            using var bodyStream = new MemoryStream();
            await Request.Body.CopyToAsync(bodyStream, HttpContext.RequestAborted);
            var content = new ByteArrayContent(bodyStream.ToArray());

            using HttpRequestMessage request = new(new HttpMethod(Request.Method), destUri) { Content = content };

            foreach (var header in Request.Headers)
            {
                if (s_excludedHeaders.Contains(header.Key))
                    continue;

                // Content-Type and other entity headers belong on the content, not the
                // request; HttpClient silently rejects them on request.Headers.
                IEnumerable<string> values = header.Value!;
                if (!request.Headers.TryAddWithoutValidation(header.Key, values))
                    content.Headers.TryAddWithoutValidation(header.Key, values);
            }

            HttpResponseMessage response;
            try
            {
                response = await s_client.SendAsync(request, HttpCompletionOption.ResponseContentRead, HttpContext.RequestAborted);
            }
            catch (HttpRequestException ex)
            {
                _logger.LogError(ex, "Failed to reach {Host}", destHost);
                Response.StatusCode = StatusCodes.Status502BadGateway;
                return null;
            }

            byte[] body = await response.Content.ReadAsByteArrayAsync();

            Response.StatusCode = (int)response.StatusCode;
            foreach (var header in response.Headers.Concat(response.Content.Headers))
            {
                if (s_excludedHeaders.Contains(header.Key) || header.Key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase))
                    continue;
                Response.Headers[header.Key] = header.Value.ToArray();
            }
            Response.ContentType = response.Content.Headers.ContentType?.ToString()
                ?? $"{Atom.Constants.SOAP_XML_MIMETYPE}; charset=utf-8";
            Response.ContentLength = body.Length;
            await Response.Body.WriteAsync(body, HttpContext.RequestAborted);
            await Response.CompleteAsync();

            return response;
        }
    }
}
