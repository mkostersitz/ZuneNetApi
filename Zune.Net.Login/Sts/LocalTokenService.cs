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
        private readonly DaReplyProtector.Cipher _daCipher;
        private readonly bool _protectDaReplies;
        private readonly HashSet<string> _proofServices;

        public LocalTokenService(ZuneNetContext database, IConfiguration config, ILogger<LocalTokenService> logger)
        {
            _database = database;
            _logger = logger;
            _lifetime = TimeSpan.FromHours(config.GetValue("Login:TokenLifetimeHours", 24));
            // Same value login.live.com reported (and Escargot still reports); it is older
            // than current client configs, so msidcrl doesn't try to fetch a newer one.
            _configVersion = config.GetValue("Login:ConfigVersion", "16.000.26889.00")!;
            // Replies to DA-signed requests are encrypted and signed with keys derived
            // from the DA session key; the block cipher can be switched for testing.
            _daCipher = DaReplyProtector.ParseCipher(config.GetValue<string>("Login:DaReplyCipher"));
            _protectDaReplies = config.GetValue("Login:ProtectDaReplies", true);
            // Services whose tokens also carry a session key. Xbox Live's KDC ticket is
            // used for Kerberos pre-auth, so msidcrl needs its proof key; without one it
            // reports PPCRL_E_UNABLE_TO_RETRIEVE_SERVICE_TOKEN (0x80048862).
            _proofServices = new HashSet<string>(
                (config.GetValue<string>("Login:ProofKeyServices") ?? "kdc.xboxlive.com")
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
                StringComparer.OrdinalIgnoreCase);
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
            byte[]? daSessionKey = null;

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
                {
                    account = await _database.GetLocalAccountAsync(entry.UserName);
                    if (entry.SessionKey != null)
                    {
                        daSessionKey = Convert.FromBase64String(entry.SessionKey);
                        try
                        {
                            foreach (string line in DaRequestVerifier.Diagnose(requestXml, daSessionKey))
                                _logger.LogInformation("DA signature check: {Line}", line);
                        }
                        catch (Exception ex)
                        {
                            _logger.LogWarning(ex, "DA signature check failed to run");
                        }
                    }
                }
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
            for (int i = 0; i < requested.Count; i++)
            {
                var rt = requested[i];
                bool legacy = string.Equals(rt.Address, RstResponseWriter.LegacyAddress, StringComparison.OrdinalIgnoreCase);
                string token = legacy ? NewToken(96) : NewCompactTicket();
                // Like login.live.com: the DA token always carries its session key; service
                // tokens under the MBI_KEY policies (e.g. messengerclear.live.com) and Login:ProofKeyServices.
                bool needsProof = legacy
                    || (rt.Policy?.StartsWith("MBI_KEY", StringComparison.OrdinalIgnoreCase) ?? false)
                    || _proofServices.Contains("*")
                    || (rt.Address != null && _proofServices.Contains(rt.Address));
                string? proof = needsProof ? Convert.ToBase64String(RandomNumberGenerator.GetBytes(24)) : null;

                await _database.AddToken(token, account.UserName, legacy ? proof : null);
                issued.Add(new IssuedToken(rt, i, legacy, token, proof));
            }

            _logger.LogInformation("RST2: signed in {User}, issued tokens for {Services}",
                account.UserName, string.Join(", ", requested.ConvertAll(t => $"{t.Address} ({t.Policy})")));

            string body = RstResponseWriter.Success(req, account, issued, now, _lifetime, _configVersion, remoteIp ?? string.Empty);
            _logger.LogInformation("RST2 reply ({Kind}): {Body}", req.IsMultiple ? "collection" : "single", MaskTokens(body));

            if (req.DaToken != null && _protectDaReplies)
            {
                if (daSessionKey == null)
                {
                    _logger.LogWarning("RST2: DA token has no stored session key (issued before this version?); sign in with the password again");
                    return Fail(req, now, RstResponseWriter.ErrorBadPassword, "The saved sign-in has expired.");
                }
                body = DaReplyProtector.Protect(body, daSessionKey, _daCipher);
                _logger.LogInformation("RST2: encrypted and signed the reply with keys derived from the DA session key ({Cipher})", _daCipher);
            }
            return new(200, body);
        }

        private Result Fail(RstRequest req, DateTime now, string code, string message)
        {
            // login.live.com answered auth failures with HTTP 200 and the fault in the body.
            return new(200, RstResponseWriter.Fault(req, now, _configVersion, code, message));
        }

        static string NewToken(int bytes) => Convert.ToBase64String(RandomNumberGenerator.GetBytes(bytes));

        /// <summary>
        /// Compact tickets travel in URLs and HTTP headers as "t=...&amp;p=", so keep them
        /// free of '&amp;', '=' and spaces. Real ones use the same base64 alphabet with
        /// '!' and '*' standing in for '+' and '/'.
        /// </summary>
        static string NewCompactTicket() =>
            "Ew" + NewToken(144).Replace('+', '!').Replace('/', '*').TrimEnd('=');

        static string MaskTokens(string xml) =>
            TokenValueRegex().Replace(xml, m => m.Groups[1].Value + "***(" + m.Groups[2].Length + ")" + m.Groups[3].Value);

        [GeneratedRegex("(<(?:\\w+:)?(?:CipherValue|BinarySecurityToken|BinarySecret)[^>]*>)([^<]*)(</)")]
        private static partial Regex TokenValueRegex();

        static string Redact(string xml) =>
            PasswordRegex().Replace(xml, "$1***$2");

        [GeneratedRegex("(<(?:\\w+:)?Password[^>]*>)[^<]*(</)", RegexOptions.IgnoreCase)]
        private static partial Regex PasswordRegex();
    }
}
