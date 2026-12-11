using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Zune.DB;
using Zune.DB.Models;

namespace Zune.Net.Login.Sts
{
    /// <summary>
    /// A stand-in for the Windows Live ID security token service. It checks the
    /// credentials against <see cref="LocalAccount"/>s and issues its own tokens,
    /// which the other Zune services resolve back to the member through the
    /// shared token table.
    /// </summary>
    public partial class LocalTokenService
    {
        private readonly ZuneNetContext _database;
        private readonly ILogger<LocalTokenService> _logger;
        private readonly TimeSpan _lifetime;
        private readonly string _configVersion;

        public LocalTokenService(ZuneNetContext database, IConfiguration config, ILogger<LocalTokenService> logger)
        {
            _database = database;
            _logger = logger;
            _lifetime = TimeSpan.FromHours(config.GetValue("Login:TokenLifetimeHours", 24));
            // Report a config version no newer than the client's cached ppcrlconfig, so
            // msidcrl does not try to download a "newer" config and then reject it.
            _configVersion = config.GetValue("Login:ConfigVersion", "1.0.0000.00")!;
        }

        public record Result(int StatusCode, string Body);

        public async Task<Result> HandleAsync(string requestXml, string? remoteIp)
        {
            _logger.LogInformation("RST2 request: {Body}", Redact(requestXml));

            RstRequest req;
            try
            {
                req = RstRequest.Parse(requestXml);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "RST2 request was not valid XML");
                return new(400, string.Empty);
            }

            var now = DateTime.UtcNow;
            LocalAccount? account = null;

            if (req.UserName != null)
            {
                account = await _database.GetLocalAccountAsync(req.UserName);
                if (account == null)
                {
                    _logger.LogWarning("RST2: unknown account {User}", req.UserName);
                    return Fail(req, now, RstResponseWriter.ErrorBadPassword, "The account does not exist on this server.");
                }
                if (req.Password == null || !PasswordHasher.Verify(account, req.Password))
                {
                    _logger.LogWarning("RST2: wrong password for {User}", req.UserName);
                    return Fail(req, now, RstResponseWriter.ErrorBadPassword, "The entered and stored passwords do not match.");
                }
            }
            else if (req.DaToken != null)
            {
                // Saved session: the client presents the DA token we issued earlier.
                var entry = await _database.GetCidByToken(req.DaToken);
                if (entry != null)
                    account = await _database.GetLocalAccountAsync(entry.UserName);
                if (account == null)
                {
                    _logger.LogWarning("RST2: unknown or expired DA token");
                    return Fail(req, now, RstResponseWriter.ErrorBadPassword, "The saved sign-in has expired.");
                }
            }
            else
            {
                _logger.LogWarning("RST2: request had neither a UsernameToken nor a DA token");
                return Fail(req, now, RstResponseWriter.ErrorBadMemberName, "No credentials were supplied.");
            }

            var requested = req.Tokens.Count > 0
                ? req.Tokens
                : new List<RequestedToken> { new("RST0", RstResponseWriter.LegacyAddress, null) };

            var issued = new List<IssuedToken>(requested.Count);
            foreach (var rt in requested)
            {
                bool legacy = string.Equals(rt.Address, RstResponseWriter.LegacyAddress, StringComparison.OrdinalIgnoreCase);
                string token = legacy ? NewToken(96) : NewCompactTicket();
                bool needsProof = legacy || (rt.Policy?.Contains("KEY", StringComparison.OrdinalIgnoreCase) ?? false);
                string? proof = needsProof ? Convert.ToBase64String(RandomNumberGenerator.GetBytes(24)) : null;

                await _database.AddToken(token, account.UserName);
                issued.Add(new IssuedToken(rt, legacy, token, proof));
            }

            _logger.LogInformation("RST2: signed in {User}, issued tokens for {Services}",
                account.UserName, string.Join(", ", requested.ConvertAll(t => $"{t.Address} ({t.Policy})")));

            string body = RstResponseWriter.Success(req, account, issued, now, _lifetime, _configVersion, remoteIp ?? string.Empty);
            return new(200, body);
        }

        private Result Fail(RstRequest req, DateTime now, string code, string message)
        {
            // SOAP 1.2 says faults are sent with HTTP 500.
            return new(500, RstResponseWriter.Fault(req, now, _configVersion, code, message));
        }

        static string NewToken(int bytes) => Convert.ToBase64String(RandomNumberGenerator.GetBytes(bytes));

        /// <summary>
        /// Compact tickets travel in URLs and HTTP headers as "t=...&amp;p=", so keep them
        /// free of '&amp;', '=' and spaces. Real ones use the same base64 alphabet with
        /// '!' and '*' standing in for '+' and '/'.
        /// </summary>
        static string NewCompactTicket() =>
            "Ew" + NewToken(144).Replace('+', '!').Replace('/', '*').TrimEnd('=');

        static string Redact(string xml) =>
            PasswordRegex().Replace(xml, "$1***$2");

        [GeneratedRegex("(<(?:\\w+:)?Password[^>]*>)[^<]*(</)", RegexOptions.IgnoreCase)]
        private static partial Regex PasswordRegex();
    }
}
