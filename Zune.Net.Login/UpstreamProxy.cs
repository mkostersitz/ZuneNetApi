using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;

namespace Zune.Net.Login
{
    /// <summary>
    /// Forwards a request unchanged to another host (login.live.com, Escargot) and
    /// copies the response back.
    /// </summary>
    public static class UpstreamProxy
    {
        public const string LOGIN_LIVE_COM = "login.live.com";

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

        /// <summary>
        /// Forwards the current request to <paramref name="destHost"/> and copies the
        /// upstream response back to the client. Returns the buffered upstream response,
        /// or null if the upstream could not be reached (a 502 has then been sent).
        /// </summary>
        public static async Task<HttpResponseMessage?> ForwardAsync(HttpContext context, string destHost, ILogger logger)
        {
            string destUri = $"https://{destHost}{context.Request.Path}{context.Request.QueryString}";

            // Buffer the body so the upstream gets a real Content-Length instead of a
            // chunked request, which login.live.com does not accept for SOAP.
            using var bodyStream = new MemoryStream();
            await context.Request.Body.CopyToAsync(bodyStream, context.RequestAborted);
            var content = new ByteArrayContent(bodyStream.ToArray());

            using HttpRequestMessage request = new(new HttpMethod(context.Request.Method), destUri) { Content = content };

            foreach (var header in context.Request.Headers)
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
                response = await s_client.SendAsync(request, HttpCompletionOption.ResponseContentRead, context.RequestAborted);
            }
            catch (HttpRequestException ex)
            {
                logger.LogError(ex, "Failed to reach {Host}", destHost);
                context.Response.StatusCode = StatusCodes.Status502BadGateway;
                return null;
            }

            byte[] body = await response.Content.ReadAsByteArrayAsync();

            context.Response.StatusCode = (int)response.StatusCode;
            foreach (var header in response.Headers.Concat(response.Content.Headers))
            {
                if (s_excludedHeaders.Contains(header.Key) || header.Key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase))
                    continue;
                context.Response.Headers[header.Key] = header.Value.ToArray();
            }
            context.Response.ContentType = response.Content.Headers.ContentType?.ToString()
                ?? $"{Atom.Constants.SOAP_XML_MIMETYPE}; charset=utf-8";
            context.Response.ContentLength = body.Length;
            await context.Response.Body.WriteAsync(body, context.RequestAborted);
            await context.Response.CompleteAsync();

            return response;
        }
    }
}
