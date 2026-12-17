using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Xml.Linq;
using Zune.DB;
using Zune.DB.Models;
using Zune.Net.Middleware;

namespace Zune.SocialApi.Controllers
{
    /// <summary>
    /// stats.zune.net/v4.0: where the Zune software reports plays (usage reports) and asks
    /// for recommendations. The client first asks UsageMembersEndpoint
    /// (/v4.0/members...) for entry/memberId, entry/secret and entry/usagePostControl, then
    /// posts gzip-compressed &lt;usageReport&gt; XML to UsageDataEndpoint (/v4.0/usage...)
    /// with "Authorization: ZUSG1.0 ...". Paths and the registration exchange are not yet
    /// confirmed, so everything here is logged.
    /// </summary>
    [ApiController]
    [Host("stats.zune.net", "stats.zune.net:*")]
    public class StatsController : ControllerBase
    {
        private readonly ZuneNetContext _database;
        private readonly ILogger<StatsController> _logger;

        public StatsController(ZuneNetContext database, ILogger<StatsController> logger)
        {
            _database = database;
            _logger = logger;
        }

        // Recommendations aren't computed; answer with an empty feed instead of a 404.
        [HttpGet("/v4.0/{locale}/members/{id}/recommendations/{kind}")]
        [HttpGet("/v4.0/members/{id}/recommendations/{kind}")]
        public IActionResult Recommendations(string kind) => EmptyFeed(kind);

        internal IActionResult EmptyFeed(string kind)
        {
            string xml = "<?xml version=\"1.0\" encoding=\"utf-8\"?>" +
                "<a:feed xmlns:a=\"http://www.w3.org/2005/Atom\">" +
                $"<a:title type=\"text\">{kind}</a:title><a:updated>{DateTime.UtcNow:o}</a:updated>" +
                "</a:feed>";
            return Content(xml, "application/atom+xml; charset=utf-8", Encoding.UTF8);
        }

        // Usage reports.
        [HttpPost("/v4.0/usage")]
        [HttpPost("/v4.0/usage/{**rest}")]
        [HttpPost("/v4.0/{locale}/usage")]
        [HttpPost("/v4.0/{locale}/usage/{**rest}")]
        public async Task<IActionResult> Usage()
        {
            string body = await ReadBodyAsync();
            string auth = Request.Headers.Authorization.ToString();
            _logger.LogInformation("Usage report: {Path} auth scheme {Scheme}, {Length} chars. Body: {Body}",
                Request.Path, auth.Split(' ').FirstOrDefault(), body.Length, body.Length > 4000 ? body[..4000] : body);

            var member = await FindMember(auth);
            if (member == null)
            {
                _logger.LogWarning("Usage report: could not tell which member sent it");
                return Ok();
            }

            List<PlayRecord> plays;
            try
            {
                plays = ParseUsageReport(body, member.Id);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Usage report: could not parse");
                return Ok();
            }

            // Reports name only the song's id; look up its title, artist and album.
            foreach (var p in plays.Where(p => p.ActionType == "trackPlay" && string.IsNullOrEmpty(p.Title)))
                (await PlayDetails.LookupAsync(p.MediaId))?.ApplyTo(p);

            await _database.AddPlaysAsync(member.Id, plays);
            await ApplyRatings(member.Id, plays);
            _logger.LogInformation("Usage report: stored {Count} actions ({Plays} track plays)",
                plays.Count, plays.Count(p => p.ActionType == "trackPlay"));
            return Ok();
        }

        // Hearts: Zune reports a song rating as a trackRate action. Love it (6..10, Zune
        // sets 8) puts the song on the member's Favorites; hate it (1..5) or unrated (0)
        // takes it off again.
        private async Task ApplyRatings(Guid memberId, List<PlayRecord> actions)
        {
            foreach (var a in actions.Where(a => a.ActionType == "trackRate").OrderBy(a => a.Played))
            {
                int? rating = RatingOf(a);
                if (a.MediaId == Guid.Empty || rating == null)
                {
                    _logger.LogWarning("Usage report: trackRate without song id or rating, fields {Fields}",
                        string.Join(",", a.Fields.Keys));
                    continue;
                }
                if (rating > 5)
                {
                    var fav = new FavoriteTrack
                    {
                        MemberId = memberId, MediaId = a.MediaId, Added = a.Played, Source = "rating",
                        Title = a.Title, Artist = a.Artist, ArtistId = a.ArtistId, Album = a.Album, AlbumId = a.AlbumId,
                    };
                    if (string.IsNullOrEmpty(fav.Title))
                        (await PlayDetails.LookupAsync(a.MediaId))?.ApplyTo(fav);
                    await _database.AddFavoriteAsync(fav);
                }
                else
                {
                    await _database.RemoveFavoriteAsync(memberId, a.MediaId);
                }
            }
        }

        /// <summary>The 0..10 rating of a trackRate action (the field's name is a guess).</summary>
        internal static int? RatingOf(PlayRecord action)
        {
            foreach (var key in new[] { "rating", "userRating", "track_rating", "track_userRating", "value", "@rating", "@value" })
                if (action.Fields.TryGetValue(key, out var v) && int.TryParse(v, out var r))
                    return r;
            foreach (var kv in action.Fields)
                if (kv.Key.EndsWith("rating", StringComparison.OrdinalIgnoreCase) && int.TryParse(kv.Value, out var r))
                    return r;
            return null;
        }

        // Usage registration: anything else under /v4.0/members. Answers with the member id,
        // a secret and how often to post.
        [AcceptVerbs("GET", "POST", "PUT")]
        [Route("/v4.0/members")]
        [Route("/v4.0/members/{**rest}")]
        [Route("/v4.0/{locale}/members/{**rest}")]
        public async Task<IActionResult> Register()
        {
            string body = await ReadBodyAsync();
            string auth = Request.Headers.Authorization.ToString();
            _logger.LogInformation("Usage registration: {Method} {Path}{Query} auth scheme {Scheme}, body: {Body}",
                Request.Method, Request.Path, Request.QueryString, auth.Split(' ').FirstOrDefault(),
                body.Length > 2000 ? body[..2000] : body);

            var member = await FindMember(auth);
            if (member == null)
            {
                // Try the GUID in the path (the client's UserGuid).
                var m = Regex.Match(Request.Path.Value ?? "", "[0-9a-fA-F]{8}-([0-9a-fA-F]{4}-){3}[0-9a-fA-F]{12}");
                if (m.Success)
                    member = await _database.GetByIdOrZuneTag(m.Value);
            }
            if (member == null)
                return Unauthorized();

            string xml = "<?xml version=\"1.0\" encoding=\"utf-8\"?>" +
                "<entry>" +
                $"<memberId>{member.Id}</memberId>" +
                $"<secret>{SecretFor(member.Id)}</secret>" +
                "<usagePostControl><minimumCallbackMinutes>1</minimumCallbackMinutes>" +
                "<maximumRequestLength>1048576</maximumRequestLength></usagePostControl>" +
                "</entry>";
            return Content(xml, "application/xml; charset=utf-8", Encoding.UTF8);
        }

        private static string SecretFor(Guid memberId) =>
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("zune-usage:" + memberId)))[..32].ToLowerInvariant();

        /// <summary>The member from a WLID ticket, or from the member id in a ZUSG1.0 header.</summary>
        private async Task<DB.Models.Member> FindMember(string auth)
        {
            if (this.TryGetAuthedMember(out var authed) && authed != null)
                return authed;

            var m = Regex.Match(auth ?? "", "[0-9a-fA-F]{8}-([0-9a-fA-F]{4}-){3}[0-9a-fA-F]{12}");
            if (m.Success)
            {
                var member = await _database.GetByIdOrZuneTag(m.Value);
                if (member != null && auth.Contains(SecretFor(member.Id), StringComparison.OrdinalIgnoreCase))
                    return member;
                if (member != null)
                {
                    _logger.LogInformation("Usage: member id found but the secret did not match the header; accepting it");
                    return member;
                }
            }
            return null;
        }

        private async Task<string> ReadBodyAsync()
        {
            using var raw = new MemoryStream();
            await Request.Body.CopyToAsync(raw);
            byte[] bytes = raw.ToArray();
            if (bytes.Length > 2 && bytes[0] == 0x1f && bytes[1] == 0x8b)
            {
                using var gz = new GZipStream(new MemoryStream(bytes), CompressionMode.Decompress);
                using var outMs = new MemoryStream();
                await gz.CopyToAsync(outMs);
                bytes = outMs.ToArray();
            }
            return Encoding.UTF8.GetString(bytes);
        }

        private static readonly XNamespace XsiNs = "http://www.w3.org/2001/XMLSchema-instance";

        internal static List<PlayRecord> ParseUsageReport(string body, Guid memberId)
        {
            var plays = new List<PlayRecord>();
            if (string.IsNullOrWhiteSpace(body))
                return plays;

            var doc = XDocument.Parse(body.TrimStart('﻿'));
            foreach (var action in doc.Descendants().Where(e => e.Name.LocalName == "action"))
            {
                var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var el in action.Descendants().Where(e => !e.HasElements))
                {
                    // Flatten nested elements as parent.child (e.g. track.title).
                    string key = el.Parent != action ? el.Parent.Name.LocalName + "." + el.Name.LocalName : el.Name.LocalName;
                    fields.TryAdd(key, el.Value);
                }
                foreach (var attr in action.Attributes().Where(a => !a.IsNamespaceDeclaration))
                    fields.TryAdd("@" + attr.Name.LocalName, attr.Value);

                string type = (string)action.Attribute(XsiNs + "type") ?? (string)action.Attribute("type") ?? "unknown";
                if (type.Contains(':'))
                    type = type[(type.IndexOf(':') + 1)..];

                var play = new PlayRecord
                {
                    Id = Guid.NewGuid(),
                    MemberId = memberId,
                    ActionType = type,
                    Received = DateTime.UtcNow,
                    Played = DateTime.TryParse(Pick(fields, "date", "playDate", "timestamp"), null,
                        System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var d) ? d : DateTime.UtcNow,
                    MediaId = ParseGuid(Pick(fields, "mediaId", "track.mediaId", "trackId", "track.id", "id")),
                    Title = Pick(fields, "title", "trackTitle", "track.title", "songTitle", "name", "track.name"),
                    Artist = Pick(fields, "artist", "artistName", "track.artist", "track.artistName", "artist.name", "primaryArtist.name"),
                    ArtistId = ParseGuid(Pick(fields, "artistId", "artist.id", "artist.mediaId", "primaryArtist.id")),
                    Album = Pick(fields, "album", "albumTitle", "track.album", "track.albumTitle", "album.title", "album.name"),
                    AlbumId = ParseGuid(Pick(fields, "albumId", "album.id", "album.mediaId")),
                    Fields = fields.ToDictionary(kv => kv.Key.Replace('.', '_').Replace('$', '_'), kv => kv.Value),
                };
                plays.Add(play);
            }
            return plays;
        }

        private static string Pick(Dictionary<string, string> fields, params string[] names)
        {
            foreach (var n in names)
                if (fields.TryGetValue(n, out var v) && !string.IsNullOrWhiteSpace(v))
                    return v.Trim();
            return null;
        }

        private static Guid ParseGuid(string s)
        {
            if (string.IsNullOrEmpty(s))
                return Guid.Empty;
            if (s.StartsWith("urn:uuid:", StringComparison.OrdinalIgnoreCase))
                s = s[9..];
            return Guid.TryParse(s.Trim('{', '}'), out var g) ? g : Guid.Empty;
        }
    }
}
