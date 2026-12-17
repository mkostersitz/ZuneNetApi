using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Atom;
using Atom.Xml;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Zune.DB;
using Zune.Net.Middleware;
using Zune.Xml.SocialApi;

// For more information on enabling Web API for empty projects, visit https://go.microsoft.com/fwlink/?LinkID=397860

namespace Zune.SocialApi.Controllers
{
    [Route("/members/")]
    [Route("/{locale}/members/")]
    [Produces(Constants.ATOM_MIMETYPE)]
    [ApiController]
    public class MembersController : ControllerBase
    {
        private readonly ZuneNetContext _database;
        private readonly ILogger<MembersController> _logger;

        public MembersController(ZuneNetContext database, ILogger<MembersController> logger)
        {
            _database = database;
            _logger = logger;
        }

        [HttpGet("{zuneTag}")]
        public async Task<ActionResult<Member>> Info(string zuneTag)
        {
            var member = await _database.GetByIdOrZuneTag(zuneTag);

            Member response;
            if (member != null)
            {
                response = member.GetXmlMember();
            }
            else
            {
                return NotFound();
            }

            return response;
        }

        // The profile picture and background: Zune asks for /members/{id or tag}/usertile
        // after sign-in. A picture the member set in Zune is served from the database;
        // otherwise the stored URL or the default tile.
        [HttpGet("{zuneTag}/usertile")]
        [HttpGet("{zuneTag}/background")]
        public async Task<IActionResult> ProfileImage(string zuneTag)
        {
            var member = await _database.GetByIdOrZuneTag(zuneTag) ?? await _database.GetByZuneTagIgnoreCase(zuneTag);
            if (member == null)
                return NotFound();

            string kind = ImageKind();
            var image = await _database.GetProfileImageAsync(member.Id, kind);
            if (image?.Data != null)
            {
                Response.Headers.CacheControl = "no-cache";
                return File(image.Data, image.ContentType ?? "image/jpeg");
            }
            if (!string.IsNullOrEmpty(image?.ResourceId))
                return Redirect($"http://image.catalog.zune.net/v3.2/en-US/image/{Uri.EscapeDataString(image.ResourceId)}?width=480&height=480");

            string stored = kind == "usertile" ? member.UserTile : member.Background;
            if (!string.IsNullOrEmpty(stored) && !stored.Contains("socialapi.zune.net", StringComparison.OrdinalIgnoreCase))
                return Redirect(stored);
            return Redirect("http://tiles.zune.net/tiles/avatar/default.jpg");
        }

        // Setting the picture or background: the client PUTs the image (e.g. image/png) to
        // its own /members/{id}/usertile or /background, or sends a catalog image id.
        [HttpPut("{zuneTag}/usertile")]
        [HttpPost("{zuneTag}/usertile")]
        [HttpPut("{zuneTag}/background")]
        [HttpPost("{zuneTag}/background")]
        [RequestSizeLimit(10_000_000)]
        public async Task<IActionResult> SetProfileImage(string zuneTag)
        {
            var member = await GetAuthedMemberFor(zuneTag);
            if (member == null)
                return Unauthorized();

            string kind = ImageKind();
            byte[] data;
            using (var ms = new MemoryStream())
            {
                await Request.Body.CopyToAsync(ms);
                data = ms.ToArray();
            }
            if (data.Length == 0)
                return BadRequest();

            var image = new DB.Models.ProfileImage
            {
                Key = DB.Models.ProfileImage.MakeKey(member.Id, kind),
                MemberId = member.Id,
                Kind = kind,
                Updated = DateTime.UtcNow,
            };

            string contentType = Request.ContentType ?? string.Empty;
            string asText = data.Length < 200 ? Encoding.UTF8.GetString(data).Trim() : null;
            if (asText != null && (contentType.StartsWith("text/") || contentType.Contains("form")) )
            {
                // A catalog image picked in Zune: the body is its resource id.
                if (asText.Contains('='))
                    asText = Uri.UnescapeDataString(asText[(asText.IndexOf('=') + 1)..]);
                image.ResourceId = asText;
            }
            else
            {
                image.Data = data;
                image.ContentType = contentType.StartsWith("image/") ? contentType : SniffImageType(data);
            }

            await _database.SetProfileImageAsync(image);
            // Drop any old external URL so the profile links to the new picture.
            await _database.SetProfileFieldAsync(member.Id,
                kind == "usertile" ? nameof(DB.Models.Member.UserTile) : nameof(DB.Models.Member.Background), null);
            _logger.LogInformation("Profile: {Kind} updated ({Bytes} bytes, {Type})", kind, data.Length, image.ContentType ?? "resource");
            return Ok();
        }

        private string ImageKind() =>
            Request.Path.Value.TrimEnd('/').EndsWith("background", StringComparison.OrdinalIgnoreCase) ? "background" : "usertile";

        private static string SniffImageType(byte[] d)
        {
            if (d.Length > 3 && d[0] == 0x89 && d[1] == 'P' && d[2] == 'N' && d[3] == 'G') return "image/png";
            if (d.Length > 2 && d[0] == 0xFF && d[1] == 0xD8) return "image/jpeg";
            if (d.Length > 2 && d[0] == 'G' && d[1] == 'I' && d[2] == 'F') return "image/gif";
            if (d.Length > 1 && d[0] == 'B' && d[1] == 'M') return "image/bmp";
            return "application/octet-stream";
        }

        // BuiltIn-RecentTracks, BuiltIn-MostPlayedArtists and BuiltIn-FavoriteTracks, shaped
        // like the archived socialapi.zune.net feeds. Plays come from the member's usage
        // reports (see StatsController); favorites from "Add to favorites" (ManageFavorites
        // below) and from hearts (trackRate actions in usage reports).
        // Plays reported before songs were looked up have only the song's id. Fill in a
        // few of the most recent ones per request; each costs a MusicBrainz lookup.
        private async Task FillPlayDetails(List<DB.Models.PlayRecord> plays)
        {
            var missing = plays.Where(p => string.IsNullOrEmpty(p.Title) && p.MediaId != Guid.Empty)
                .Select(p => p.MediaId).Distinct().Take(8).ToList();
            foreach (var mediaId in missing)
            {
                var info = await PlayDetails.LookupAsync(mediaId);
                if (info == null)
                    continue;
                await _database.SetPlayDetailsAsync(mediaId, info.Title, info.Artist, info.ArtistId, info.Album, info.AlbumId);
                foreach (var p in plays.Where(p => p.MediaId == mediaId))
                    info.ApplyTo(p);
            }
        }

        private async Task FillFavoriteDetails(List<DB.Models.FavoriteTrack> favs)
        {
            var missing = favs.Where(f => string.IsNullOrEmpty(f.Title) && f.MediaId != Guid.Empty)
                .Select(f => f.MediaId).Distinct().Take(8).ToList();
            foreach (var mediaId in missing)
            {
                var info = await PlayDetails.LookupAsync(mediaId);
                if (info == null)
                    continue;
                await _database.SetFavoriteDetailsAsync(mediaId, info.Title, info.Artist, info.ArtistId, info.Album, info.AlbumId);
                foreach (var f in favs.Where(f => f.MediaId == mediaId))
                    info.ApplyTo(f);
            }
        }

        /// <summary>
        /// The songs whose latest rating is love it (6..10; Zune sets 8). Hate it or unrated
        /// (0..5) takes a song off again. Ratings of songs the client hasn't matched to the
        /// catalog carry no id, only title, artist and album; those get an id made from the
        /// names so the list can tell them apart.
        /// </summary>
        internal static List<DB.Models.PlayRecord> LovedSongs(IEnumerable<DB.Models.PlayRecord> ratings)
        {
            var latest = new Dictionary<string, (DB.Models.PlayRecord Rate, int Rating)>();
            foreach (var r in ratings.OrderBy(r => r.Played))
            {
                int? rating = StatsController.RatingOf(r);
                if (rating == null || (r.MediaId == Guid.Empty && string.IsNullOrEmpty(r.Title)))
                    continue;
                latest[SongKey(r)] = (r, rating.Value);
            }
            return latest.Values.Where(v => v.Rating > 5).Select(v => new DB.Models.PlayRecord
            {
                MediaId = v.Rate.MediaId != Guid.Empty ? v.Rate.MediaId : NameId(v.Rate),
                Played = v.Rate.Played,
                Title = v.Rate.Title, Artist = v.Rate.Artist, ArtistId = v.Rate.ArtistId,
                Album = v.Rate.Album, AlbumId = v.Rate.AlbumId,
            }).ToList();
        }

        private static string SongKey(DB.Models.PlayRecord r) => r.MediaId != Guid.Empty
            ? r.MediaId.ToString()
            : $"{r.Title}|{r.Artist}|{r.Album}".ToLowerInvariant();

        private static Guid NameId(DB.Models.PlayRecord r) =>
            new Guid(System.Security.Cryptography.MD5.HashData(Encoding.UTF8.GetBytes("zune-song:" + SongKey(r))));

        // "Add to favorites" / "Remove from favorites" (ComposerHelper.ManageFavorites):
        // the client posts "add track {id},{id}" or "delete track {id},..." to its own
        // /members/{guid}/playlists/BuiltIn-FavoriteTracks. Ids are catalog track ids.
        [HttpPost("{zuneTag}/playlists/{playlist}")]
        [HttpPut("{zuneTag}/playlists/{playlist}")]
        public async Task<IActionResult> ManageFavorites(string zuneTag, string playlist)
        {
            var member = await GetAuthedMemberFor(zuneTag);
            if (member == null)
                return Unauthorized();
            if (!playlist.Equals("BuiltIn-FavoriteTracks", StringComparison.OrdinalIgnoreCase))
                return NotFound();

            string body = (await ReadBodyAsync()).Trim();
            var parsed = ParseFavoritesRequest(body);
            if (parsed == null)
            {
                _logger.LogWarning("Favorites: unknown request {Body}", body.Split(' ').FirstOrDefault());
                return BadRequest();
            }

            var (add, ids) = parsed.Value;
            foreach (var id in ids)
            {
                if (add)
                {
                    var fav = new DB.Models.FavoriteTrack
                    {
                        MemberId = member.Id, MediaId = id, Added = DateTime.UtcNow, Source = "favorites",
                    };
                    (await PlayDetails.LookupAsync(id))?.ApplyTo(fav);
                    await _database.AddFavoriteAsync(fav);
                }
                else
                {
                    await _database.RemoveFavoriteAsync(member.Id, id);
                }
            }
            _logger.LogInformation("Favorites: {Action} {Count} songs", add ? "added" : "removed", ids.Count);
            return Ok();
        }

        /// <summary>Parses "add track {id},{id}" / "delete track {id}"; null if it isn't one.</summary>
        internal static (bool Add, List<Guid> Ids)? ParseFavoritesRequest(string body)
        {
            var parts = (body ?? string.Empty).Trim().Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 3 || !parts[1].Equals("track", StringComparison.OrdinalIgnoreCase))
                return null;
            bool add;
            if (parts[0].Equals("add", StringComparison.OrdinalIgnoreCase)) add = true;
            else if (parts[0].Equals("delete", StringComparison.OrdinalIgnoreCase)) add = false;
            else return null;

            var ids = new List<Guid>();
            foreach (var raw in parts[2].Split(new[] { ',', ' ' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string s = raw.Trim();
                if (s.StartsWith("urn:uuid:", StringComparison.OrdinalIgnoreCase))
                    s = s[9..];
                if (Guid.TryParse(s.Trim('{', '}'), out var g) && g != Guid.Empty)
                    ids.Add(g);
            }
            return (add, ids);
        }

        [HttpGet("{zuneTag}/playlists/{playlist}")]
        public async Task<IActionResult> Playlist(string zuneTag, string playlist)
        {
            var member = await _database.GetByIdOrZuneTag(zuneTag) ?? await _database.GetByZuneTagIgnoreCase(zuneTag);
            if (member == null)
                return NotFound();

            string X(string s) => System.Security.SecurityElement.Escape(s ?? string.Empty);
            string requestUrl = Request.Scheme + "://" + Request.Host + Request.Path;
            string title = playlist.ToLowerInvariant() switch
            {
                "builtin-recenttracks" => "Recently Played Songs",
                "builtin-mostplayedartists" => "Most Played Artists",
                "builtin-favoritetracks" => "Favorite Songs",
                _ => playlist,
            };

            bool favorites = playlist.Equals("BuiltIn-FavoriteTracks", StringComparison.OrdinalIgnoreCase);
            List<DB.Models.PlayRecord> plays;
            if (favorites)
            {
                // Songs added with "Add to favorites", plus songs whose latest rating is a
                // heart. Shown newest first, like the plays; Played holds when it was added.
                var favs = await _database.GetFavoritesAsync(member.Id, 50);
                await FillFavoriteDetails(favs);
                plays = favs.Select(f => new DB.Models.PlayRecord
                {
                    MediaId = f.MediaId, Played = f.Added,
                    Title = f.Title, Artist = f.Artist, ArtistId = f.ArtistId, Album = f.Album, AlbumId = f.AlbumId,
                }).ToList();
                plays.AddRange(LovedSongs(await _database.GetRatingsAsync(member.Id)));
                plays = plays.OrderByDescending(p => p.Played).ToList();
            }
            else
            {
                plays = await _database.GetPlaysAsync(member.Id, 2000);
                await FillPlayDetails(plays);
            }

            var sb = new StringBuilder();
            sb.Append("<?xml version=\"1.0\" encoding=\"utf-8\"?>");
            sb.Append("<a:feed xmlns:a=\"http://www.w3.org/2005/Atom\" xmlns=\"http://schemas.zune.net/profiles/2008/01\" xmlns:c=\"http://schemas.zune.net/catalog/music/2007/10\">");
            sb.Append($"<a:link rel=\"self\" type=\"application/atom+xml\" href=\"{X(requestUrl)}\" />");
            sb.Append($"<a:updated>{(plays.Count > 0 ? plays[0].Played : DateTime.UtcNow):o}</a:updated>");
            sb.Append($"<a:title type=\"text\">{X(member.ZuneTag)}'s {title}</a:title>");
            sb.Append($"<a:author><a:name>{X(member.ZuneTag)}</a:name><a:uri>{X(member.GetUrl())}</a:uri></a:author>");
            sb.Append($"<a:id>urn:x-zune-userplaylist:{X(member.ZuneTag)}-{X(playlist)}</a:id>");

            IEnumerable<DB.Models.PlayRecord> entries;
            if (playlist.Equals("BuiltIn-MostPlayedArtists", StringComparison.OrdinalIgnoreCase))
            {
                var top = plays.Where(p => !string.IsNullOrEmpty(p.Artist))
                    .GroupBy(p => p.Artist, StringComparer.OrdinalIgnoreCase)
                    .OrderByDescending(g => g.Count()).Take(8).ToList();
                sb.Append("<artists>");
                foreach (var g in top)
                    sb.Append($"<artist><id>urn:uuid:{g.First().ArtistId}</id><name>{X(g.First().Artist)}</name></artist>");
                sb.Append("</artists>");
                // One recent track per top artist, as the real feed did.
                entries = top.Select(g => g.First());
            }
            else
            {
                // Most recent first, one entry per song.
                entries = plays.Where(p => !string.IsNullOrEmpty(p.Title) || p.MediaId != Guid.Empty)
                    .GroupBy(p => p.MediaId != Guid.Empty ? p.MediaId.ToString() : (p.Title + "|" + p.Artist).ToLowerInvariant())
                    .Select(g => g.First()).Take(favorites ? 50 : 20);
            }
            sb.Append("<a:rights>Copyright (c) Microsoft Corporation.  All rights reserved.</a:rights>");

            foreach (var p in entries)
            {
                sb.Append("<a:entry>");
                sb.Append($"<a:updated>{p.Played:o}</a:updated>");
                sb.Append($"<a:title type=\"text\">{X(p.Title)}</a:title><a:content type=\"html\" />");
                sb.Append("<a:author><a:name>Microsoft Corporation</a:name><a:uri>http://www.zune.net/</a:uri></a:author>");
                sb.Append($"<a:id>urn:uuid:{p.MediaId}</a:id>");
                if (playlist.Equals("BuiltIn-MostPlayedArtists", StringComparison.OrdinalIgnoreCase))
                    sb.Append($"<artist><id>urn:uuid:{p.ArtistId}</id><name>{X(p.Artist)}</name></artist>");
                sb.Append("<c:track>");
                sb.Append($"<c:id>urn:uuid:{p.MediaId}</c:id><c:title>{X(p.Title)}</c:title><c:sortTitle>{X(p.Title)}</c:sortTitle>");
                sb.Append($"<c:primaryArtist><c:id>urn:uuid:{p.ArtistId}</c:id><c:name>{X(p.Artist)}</c:name></c:primaryArtist>");
                sb.Append($"<c:album><c:id>urn:uuid:{p.AlbumId}</c:id><c:title>{X(p.Album)}</c:title></c:album>");
                sb.Append("</c:track>");
                sb.Append("</a:entry>");
            }
            sb.Append("</a:feed>");
            return Content(sb.ToString(), "application/atom+xml; charset=utf-8", Encoding.UTF8);
        }

        [HttpGet("{zuneTag}/friends")]
        public async Task<ActionResult<Feed<Member>>> Friends(string zuneTag)
        {
            string requestUrl = Request.Scheme + "://" + Request.Host + Request.Path;

            var member = await _database.GetByIdOrZuneTag(zuneTag);
            if (member == null)
                return NotFound();

            var feed = new Feed<Member>
            {
                Namespace = Constants.ZUNE_PROFILES_NAMESPACE,
                Links = { new Link(requestUrl) },
                Updated = DateTime.UtcNow,
                Title = member.ZuneTag + "'s Friends",
                Author = new Author
                {
                    Name = member.ZuneTag,
                    Url = "http://social.zune.net/member/" + member.ZuneTag
                },
                Id = member.Id.ToString(),
                Entries = new(),
                Rights = "Copyright (c) Microsoft Corporation.  All rights reserved."
            };

            if (member.Friends != null)
                foreach (var friendId in member.Friends)
                {
                    var friend = await _database.GetAsync(friendId);
                    if (friend != null)
                        feed.Entries.Add(friend.GetXmlMember());
                }

            return feed;
        }

        // The Zune software removes a friend by posting "delete user {tag}" (text/plain)
        // to its own /members/{id}/friends. Friends are added by accepting a friend request
        // in the inbox (see Zune.Net.Inbox).
        [HttpPost("{zuneTag}/friends")]
        [HttpPut("{zuneTag}/friends")]
        public async Task<IActionResult> ManageFriends(string zuneTag)
        {
            var member = await GetAuthedMemberFor(zuneTag);
            if (member == null)
                return Unauthorized();

            string body = (await ReadBodyAsync()).Trim();
            const string deletePrefix = "delete user ";
            if (body.StartsWith(deletePrefix, StringComparison.OrdinalIgnoreCase))
            {
                var friend = await _database.GetByZuneTagIgnoreCase(body[deletePrefix.Length..].Trim());
                if (friend != null)
                    await _database.RemoveFriendshipAsync(member.Id, friend.Id);
                _logger.LogInformation("Friends: removed a friend");
                return Ok();
            }

            _logger.LogWarning("Friends: unknown request {Body}", body.Split(' ').FirstOrDefault());
            return BadRequest();
        }

        // Profile edits: the client PUTs (seen in the logs) the new value (text/plain) to
        // /members/{id}/displayname, /location, /status or /bio.
        [HttpPost("{zuneTag}/displayname")]
        [HttpPut("{zuneTag}/displayname")]
        [HttpPost("{zuneTag}/location")]
        [HttpPut("{zuneTag}/location")]
        [HttpPost("{zuneTag}/status")]
        [HttpPut("{zuneTag}/status")]
        [HttpPost("{zuneTag}/bio")]
        [HttpPut("{zuneTag}/bio")]
        public async Task<IActionResult> EditProfile(string zuneTag)
        {
            string field = Request.Path.Value.TrimEnd('/').Split('/').Last().ToLowerInvariant();
            var member = await GetAuthedMemberFor(zuneTag);
            if (member == null)
                return Unauthorized();

            string value = (await ReadBodyAsync()).Trim();
            int max = field switch { "displayname" => 15, "location" => 30, "status" => 60, _ => 300 };
            if (value.Length > max)
                value = value[..max];

            string property = field switch
            {
                "displayname" => nameof(DB.Models.Member.DisplayName),
                "location" => nameof(DB.Models.Member.Location),
                "status" => nameof(DB.Models.Member.Status),
                _ => nameof(DB.Models.Member.Bio),
            };
            await _database.SetProfileFieldAsync(member.Id, property, value);
            _logger.LogInformation("Profile: {Field} updated ({ContentType}, {Length} chars)", field, Request.ContentType, value.Length);
            return Ok();
        }

        // comments.zune.net/members/{tag}/comments: the profile wall.
        [HttpGet("{zuneTag}/comments")]
        public async Task<ActionResult<Feed<Comment>>> Comments(string zuneTag)
        {
            string requestUrl = Request.Scheme + "://" + Request.Host + Request.Path;

            var member = await _database.GetByIdOrZuneTag(zuneTag) ?? await _database.GetByZuneTagIgnoreCase(zuneTag);
            if (member == null)
                return NotFound();

            var all = await _database.GetCommentsAsync(member.Id);
            int startIndex = int.TryParse((string)Request.Query["startIndex"], out var si) && si > 0 ? si : 1;
            int chunkSize = int.TryParse((string)Request.Query["chunkSize"], out var cs) && cs > 0 ? cs : 10;

            var feed = new Feed<Comment>
            {
                Namespace = Constants.ZUNE_PROFILES_NAMESPACE,
                Links = { new Link(requestUrl) },
                Updated = all.Count > 0 ? all[0].Posted : DateTime.UtcNow,
                Title = member.ZuneTag + "'s Comments",
                Id = member.Id.ToString(),
                Entries = new(),
                Rights = "Copyright (c) Microsoft Corporation.  All rights reserved."
            };
            foreach (var c in all.Skip(startIndex - 1).Take(chunkSize))
                feed.Entries.Add(ToXmlComment(c));

            return feed;
        }

        // The client posts the comment text and reads feed/entry/id from the answer.
        [HttpPost("{zuneTag}/comments")]
        [HttpPut("{zuneTag}/comments")]
        public async Task<ActionResult<Feed<Comment>>> AddComment(string zuneTag)
        {
            if (!this.TryGetAuthedMember(out var author) || author == null)
                return Unauthorized();

            var profile = await _database.GetByIdOrZuneTag(zuneTag) ?? await _database.GetByZuneTagIgnoreCase(zuneTag);
            if (profile == null)
                return NotFound();

            string text = (await ReadBodyAsync()).Trim();
            if (text.Length == 0)
                return BadRequest();
            if (text.Length > 1000)
                text = text[..1000];

            var comment = new DB.Models.ProfileComment
            {
                Id = Guid.NewGuid(),
                ProfileId = profile.Id,
                AuthorId = author.Id,
                AuthorTag = author.ZuneTag,
                Text = text,
                Posted = DateTime.UtcNow,
            };
            await _database.AddCommentAsync(comment);
            _logger.LogInformation("Comments: comment added");

            return new Feed<Comment>
            {
                Namespace = Constants.ZUNE_PROFILES_NAMESPACE,
                Title = profile.ZuneTag + "'s Comments",
                Id = profile.Id.ToString(),
                Updated = comment.Posted,
                Entries = { ToXmlComment(comment) },
            };
        }

        [HttpDelete("{zuneTag}/comments/{commentId}")]
        public async Task<IActionResult> DeleteComment(string zuneTag, string commentId)
        {
            if (!this.TryGetAuthedMember(out var me) || me == null)
                return Unauthorized();

            if (commentId.StartsWith(DB.Models.ProfileComment.ID_PREFIX))
                commentId = commentId[DB.Models.ProfileComment.ID_PREFIX.Length..];
            if (!Guid.TryParse(commentId, out var id))
                return NotFound();

            var comment = await _database.GetCommentAsync(id);
            if (comment == null)
                return Ok();
            // The profile owner and the comment's author may delete it.
            if (comment.ProfileId != me.Id && comment.AuthorId != me.Id)
                return Forbid();

            await _database.DeleteCommentAsync(id);
            return Ok();
        }

        private static Comment ToXmlComment(DB.Models.ProfileComment c) => new()
        {
            Id = c.Id.ToString(),
            Title = c.AuthorTag,
            Content = c.Text,
            Updated = c.Posted,
            Author = new Author
            {
                Name = c.AuthorTag,
                Url = "http://social.zune.net/member/" + c.AuthorTag
            },
        };

        private async Task<string> ReadBodyAsync()
        {
            if (Request.HasFormContentType)
            {
                var form = await Request.ReadFormAsync();
                // A form post carries the value in its single (or only meaningful) field.
                return form.Count == 0 ? string.Empty : (string)form[form.Keys.First()];
            }

            using var reader = new StreamReader(Request.Body, Encoding.UTF8);
            return await reader.ReadToEndAsync();
        }

        /// <summary>The signed-in member, if the tag or id in the URL is theirs.</summary>
        private async Task<DB.Models.Member> GetAuthedMemberFor(string zuneTagOrId)
        {
            if (!this.TryGetAuthedMember(out var authed) || authed == null)
                return null;

            if (string.Equals(authed.ZuneTag, zuneTagOrId, StringComparison.OrdinalIgnoreCase)
                || authed.Id.ToString().Equals(zuneTagOrId, StringComparison.OrdinalIgnoreCase)
                || authed.UserReadID.ToString().Equals(zuneTagOrId, StringComparison.OrdinalIgnoreCase))
                return authed;

            var named = await _database.GetByIdOrZuneTag(zuneTagOrId);
            return named?.Id == authed.Id ? authed : null;
        }

        [HttpGet("{zuneTag}/badges")]
        public async Task<ActionResult<Feed<Badge>>> Badges(string zuneTag)
        {
            string requestUrl = Request.Scheme + "://" + Request.Host + Request.Path;

            var member = await _database.GetByIdOrZuneTag(zuneTag);
            if (member == null)
                return NotFound();

            Badge badge1 = new()
            {
                Description = "Restore the Zune social",
                TypeId = BadgeType.ActiveForumsBadge_Gold,
                Title = "Necromancer",
                // Zune's image loader knows only http, res and file links: an https
                // image makes it crash when the badge is opened. Serve it ourselves.
                Image = $"http://{Request.Host}/en-US/members/{Uri.EscapeDataString(member.ZuneTag)}/badges/necromancer.png",
                Media = new()
                {
                    Id = Guid.NewGuid(),
                    Type = "Application",
                }
            };

            var feed = new Feed<Badge>
            {
                Id = Guid.Empty.ToString(),
                Links = { new Link(requestUrl) },
                Title = member.ZuneTag + "'s Badges",
                Entries =
                {
                    badge1
                }
            };

            // Listener badges, earned from the member's play history.
            string imageBase = $"http://{Request.Host}/en-US/members/{Uri.EscapeDataString(member.ZuneTag)}/badges/";
            var plays = await _database.GetPlaysAsync(member.Id, 20000);
            await FillPlayDetails(plays);
            foreach (var b in ListenerBadges(plays, imageBase))
                feed.Entries.Add(b);

            return feed;
        }

        // Plays needed for an artist or album listener badge: bronze, silver, gold.
        static readonly int[] ArtistBadgeLevels = { 25, 100, 250 };
        static readonly int[] AlbumBadgeLevels = { 10, 30, 75 };
        const int MaxBadgesPerKind = 12;

        static IEnumerable<Badge> ListenerBadges(IEnumerable<DB.Models.PlayRecord> plays, string imageBase)
        {
            var list = plays.ToList();
            var artists = list.Where(p => p.ArtistId != Guid.Empty)
                .GroupBy(p => p.ArtistId)
                .Select(g => (Id: g.Key, Name: g.FirstOrDefault(p => !string.IsNullOrEmpty(p.Artist))?.Artist, Count: g.Count()));
            var albums = list.Where(p => p.AlbumId != Guid.Empty)
                .GroupBy(p => p.AlbumId)
                .Select(g => (Id: g.Key, Name: g.FirstOrDefault(p => !string.IsNullOrEmpty(p.Album))?.Album, Count: g.Count()));

            foreach (var b in Earned(artists, ArtistBadgeLevels, "Artist", "artist",
                         new[] { BadgeType.ActiveArtistListener_Bronze, BadgeType.ActiveArtistListener_Silver, BadgeType.ActiveArtistListener_Gold }, imageBase))
                yield return b;
            foreach (var b in Earned(albums, AlbumBadgeLevels, "Album", "album",
                         new[] { BadgeType.ActiveAlbumListener_Bronze, BadgeType.ActiveAlbumListener_Silver, BadgeType.ActiveAlbumListener_Gold }, imageBase))
                yield return b;
        }

        static IEnumerable<Badge> Earned(IEnumerable<(Guid Id, string Name, int Count)> groups, int[] levels,
            string mediaType, string imageKind, BadgeType[] types, string imageBase)
        {
            string[] metals = { "bronze", "silver", "gold" };
            string[] titles = { "Bronze", "Silver", "Gold" };
            foreach (var g in groups.Where(g => g.Count >= levels[0])
                         .OrderByDescending(g => g.Count).Take(MaxBadgesPerKind))
            {
                int level = levels.Count(l => g.Count >= l) - 1;
                string name = string.IsNullOrEmpty(g.Name) ? (mediaType == "Artist" ? "this artist" : "this album") : g.Name;
                yield return new Badge
                {
                    Title = $"{titles[level]} {mediaType.ToLowerInvariant()} listener",
                    TypeId = types[level],
                    Description = level < levels.Length - 1
                        ? $"Played {name} {g.Count} times. {levels[level + 1] - g.Count} more for {titles[level + 1].ToLowerInvariant()}."
                        : $"Played {name} {g.Count} times.",
                    Image = imageBase + $"{imageKind}-{metals[level]}.png",
                    Media = new() { Id = g.Id, Type = mediaType },
                };
            }
        }

        [HttpGet("{zuneTag}/badges/{name}.png")]
        public IActionResult BadgeImage(string zuneTag, string name)
        {
            var stream = typeof(MembersController).Assembly
                .GetManifestResourceStream($"badges/badge-{name.ToLowerInvariant()}.png");
            if (stream == null)
                return NotFound();
            return File(stream, "image/png");
        }

        // People search: the Zune PC's search page asks socialapi /{locale}/members?q={text}
        // alongside the catalog searches. Matches Zune tags and display names.
        [HttpGet("")]
        public async Task<ActionResult<Feed<Member>>> Search()
        {
            string requestUrl = Request.Scheme + "://" + Request.Host + Request.Path;

            if (!Request.Query.TryGetValue("q", out var queries) || queries.Count < 1)
                return BadRequest();
            // Zune escapes the search text twice (q=the%2520pump%2520club in the nginx log),
            // so one more unescape turns "the%20pump%20club" back into "the pump club".
            string query = queries[0] ?? string.Empty;
            if (query.Contains('%'))
                query = Uri.UnescapeDataString(query);
            query = query.Trim();

            var feed = new Feed<Member>
            {
                Namespace = Constants.ZUNE_PROFILES_NAMESPACE,
                Links = { new Link(requestUrl) },
                Updated = DateTime.UtcNow,
                Title = query + " results",
                Author = new Author
                {
                    Name = "ZuneDev",
                    Url = "http://social.zune.net"
                },
                Entries = new(),
                Rights = "Copyright (c) Microsoft Corporation.  All rights reserved."
            };

            var members = await _database.GetAsync();
            if (query.Length > 0)
                foreach (var member in members.Where(m =>
                             (m.ZuneTag?.Contains(query, StringComparison.InvariantCultureIgnoreCase) ?? false)
                             || (m.DisplayName?.Contains(query, StringComparison.InvariantCultureIgnoreCase) ?? false))
                         .OrderBy(m => m.ZuneTag, StringComparer.OrdinalIgnoreCase)
                         .Take(50))
                    feed.Entries.Add(member.GetXmlMember());

            return feed;
        }
    }
}
