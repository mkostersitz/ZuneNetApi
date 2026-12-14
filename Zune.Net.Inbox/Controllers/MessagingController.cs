using Atom.Xml;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Zune.DB;
using Zune.DB.Models;
using Zune.Net.Middleware;
using Zune.Xml.Inbox;

namespace Zune.Net.Inbox.Controllers
{
    /// <summary>
    /// inbox.zune.net: sending messages and friend requests, and each member's inbox.
    /// The Zune software calls these under https://inbox.zune.net/{locale}.
    /// </summary>
    [ApiController]
    [Route("/{locale}/messaging/{zuneTag}")]
    [Route("/messaging/{zuneTag}")]
    public class MessagingController : ControllerBase
    {
        private const int MaxTextLength = 230; // the client's own limit

        private readonly ZuneNetContext _database;
        private readonly ILogger<MessagingController> _logger;

        public MessagingController(ZuneNetContext database, ILogger<MessagingController> logger)
        {
            _database = database;
            _logger = logger;
        }

        // ---- Sending ----

        // The client posts recipients=tag1,tag2&text=...&type=message (or type=song&mediaid=...,
        // type=friendrequest, type=card&zunetag=..., type=podcast&podcasturl=...) as a form.
        [HttpPost("send")]
        public async Task<IActionResult> Send(string zuneTag)
        {
            var sender = await GetAuthedMemberFor(zuneTag);
            if (sender == null)
            {
                _logger.LogWarning("Send refused: no signed-in member for this tag");
                return Unauthorized();
            }

            IFormCollection form;
            try
            {
                form = await Request.ReadFormAsync();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Send: body was not a form ({ContentType})", Request.ContentType);
                return SendResult(false, "InvalidMessage");
            }

            string type = ((string)form["type"] ?? "message").Trim().ToLowerInvariant();
            string text = form["text"];
            if (text?.Length > MaxTextLength)
                text = text[..MaxTextLength];

            var recipientTags = ((string)form["recipients"] ?? string.Empty)
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (recipientTags.Count == 0)
                return SendResult(false, "InvalidRecipient");

            var recipients = new List<Member>();
            foreach (var tag in recipientTags)
            {
                var recipient = await _database.GetByZuneTagIgnoreCase(tag);
                if (recipient == null)
                {
                    _logger.LogInformation("Send: unknown recipient");
                    return SendResult(false, "InvalidRecipient");
                }
                recipients.Add(recipient);
            }

            Guid.TryParse((string)form["mediaid"], out var mediaId);
            Guid.TryParse((string)form["podcastmediaid"], out var podcastMediaId);
            bool.TryParse((string)form["wishlist"], out var wishlist);

            foreach (var recipient in recipients)
            {
                if (type == "friendrequest" && (recipient.Id == sender.Id || (sender.Friends?.Contains(recipient.Id) ?? false)))
                    continue;

                await _database.AddMessageAsync(new InboxMessage
                {
                    Id = Guid.NewGuid(),
                    RecipientId = recipient.Id,
                    RecipientTag = recipient.ZuneTag,
                    SenderId = sender.Id,
                    SenderTag = sender.ZuneTag,
                    Type = type,
                    Text = text,
                    Subject = MakeSubject(type, text, sender, form),
                    Received = DateTime.UtcNow,
                    MediaId = mediaId,
                    Wishlist = wishlist,
                    ZuneTag = form["zunetag"],
                    PodcastName = form["podcastname"],
                    PodcastUrl = form["podcasturl"],
                    PodcastMediaId = podcastMediaId,
                    PlaylistName = form["playlistname"],
                });
            }

            _logger.LogInformation("Send: {Type} delivered to {Count} recipient(s)", type, recipients.Count);
            return SendResult(true, null);
        }

        private static string MakeSubject(string type, string text, Member sender, IFormCollection form)
        {
            string who = sender.GetDisplayName();
            return type switch
            {
                "friendrequest" => $"{who} wants to be your friend",
                "card" => $"{who} sent you a profile: {form["zunetag"]}",
                "podcast" => $"{who} sent you a podcast: {form["podcastname"]}",
                "message" => string.IsNullOrWhiteSpace(text) ? $"Message from {who}" : Truncate(text, 60),
                _ => $"{who} sent you a {type}",
            };
        }

        private static string Truncate(string s, int max) => s.Length <= max ? s : s[..(max - 3)] + "...";

        // The client reads Result/Success (and on failure Result/ResultCategory, with values
        // such as InvalidRecipient) from the send response.
        private ContentResult SendResult(bool success, string category)
        {
            var sb = new StringBuilder("<Result>");
            sb.Append("<Success>").Append(success ? "True" : "False").Append("</Success>");
            if (!success)
                sb.Append("<Result>").Append(category).Append("</Result><ResultCategory>").Append(category).Append("</ResultCategory>");
            sb.Append("</Result>");
            return Content(sb.ToString(), "text/xml; charset=utf-8", Encoding.UTF8);
        }

        // ---- Inbox ----

        // Zune asks for /messaging/{zuneTag}/inbox/unreadcount right after sign-in.
        [HttpGet("inbox/unreadcount")]
        public async Task<IActionResult> UnreadCount(string zuneTag)
        {
            var member = await _database.GetByZuneTagIgnoreCase(zuneTag) ?? await _database.GetByIdOrZuneTag(zuneTag);
            if (member == null)
                return NotFound();

            return Content((await _database.CountUnreadAsync(member.Id)).ToString());
        }

        // The inbox list. The client appends a request type to /inbox; any of them lists.
        [HttpGet("inbox")]
        [HttpGet("inbox/{requestType}")]
        public async Task<IActionResult> List(string locale, string zuneTag, string requestType = null)
        {
            var member = await GetAuthedMemberFor(zuneTag);
            if (member == null)
                return Unauthorized();

            string selfUrl = $"{InboxBase(locale)}/messaging/{zuneTag}/inbox";
            var feed = new Feed<MessageRoot>
            {
                Id = "urn:uuid:" + member.Id,
                Title = "Inbox",
                Links = { new Link(selfUrl) },
                Updated = DateTime.UtcNow,
                Author = new Author { Name = member.ZuneTag, Url = member.GetUrl() },
            };

            foreach (var msg in await _database.GetInboxAsync(member.Id))
            {
                feed.Entries.Add(new MessageRoot
                {
                    Id = Message.ID_PREFIX + msg.Id,
                    From = new Author { Name = msg.SenderTag, Url = "http://social.zune.net/member/" + msg.SenderTag },
                    Type = msg.Type,
                    Subject = msg.Subject,
                    Received = msg.Received,
                    DetailsLink = new Link(DetailsUrl(locale, zuneTag, msg.Id)),
                    Status = msg.IsRead ? "read" : "unread",
                    Wishlist = msg.Wishlist,
                    MediaId = msg.MediaId,
                });
            }

            return Ok(feed);
        }

        [HttpGet("inbox/details/{id}")]
        public async Task<IActionResult> Details(string locale, string zuneTag, string id)
        {
            var (member, msg) = await GetOwnMessage(zuneTag, id);
            if (member == null)
                return Unauthorized();
            if (msg == null)
                return NotFound();

            string detailsUrl = DetailsUrl(locale, zuneTag, msg.Id);
            var details = new MessageDetails
            {
                Id = Message.ID_PREFIX + msg.Id,
                Title = msg.Subject,
                Updated = msg.Received,
                TextContent = msg.Text ?? string.Empty,
                ZuneTag = msg.SenderTag,
                UserTile = $"http://socialapi.zune.net/members/{Uri.EscapeDataString(msg.SenderTag)}/usertile",
                MediaId = msg.MediaId == Guid.Empty ? null : msg.MediaId.ToString(),
                PodcastMediaId = msg.PodcastMediaId == Guid.Empty ? null : msg.PodcastMediaId.ToString(),
                PodcastName = msg.PodcastName,
                PodcastUrl = msg.PodcastUrl,
                PlaylistName = msg.PlaylistName,
                AltLink = new Link("http://social.zune.net/member/" + msg.SenderTag),
            };
            // Accept/reject and mark-as-read are posted back to the message.
            details.ReplyLink = new Link(detailsUrl);

            return Ok(details);
        }

        // The client sends READ, ACCEPT or REJECT (text/plain) to a message.
        // The client sends these with PUT (seen in the logs); POST is accepted too.
        [HttpPut("inbox/details/{id}")]
        [HttpPost("inbox/details/{id}")]
        [HttpPut("inbox/{id:guid}")]
        [HttpPost("inbox/{id:guid}")]
        public async Task<IActionResult> Act(string zuneTag, string id)
        {
            var (member, msg) = await GetOwnMessage(zuneTag, id);
            if (member == null)
                return Unauthorized();
            if (msg == null)
                return NotFound();

            string body;
            using (var reader = new StreamReader(Request.Body, Encoding.UTF8))
                body = (await reader.ReadToEndAsync()).Trim();
            // The body's exact shape isn't confirmed (bare word, form field or XML), so look
            // for the keyword anywhere in it.
            string upper = body.ToUpperInvariant();
            string action = upper.Contains("REJECT") ? "REJECT"
                : upper.Contains("ACCEPT") ? "ACCEPT"
                : upper.Contains("DELETE") ? "DELETE"
                : upper.Contains("READ") || upper.Length == 0 ? "READ"
                : upper;
            _logger.LogInformation("Inbox: {Method} body ({ContentType}): {Body}", Request.Method, Request.ContentType,
                body.Length > 200 ? body[..200] : body);

            switch (action)
            {
                case "ACCEPT":
                    if (msg.Type == "friendrequest")
                        await _database.AddFriendshipAsync(msg.RecipientId, msg.SenderId);
                    await _database.DeleteMessageAsync(msg.Id);
                    break;
                case "REJECT":
                case "DELETE":
                    await _database.DeleteMessageAsync(msg.Id);
                    break;
                case "READ":
                case "":
                    await _database.MarkMessageReadAsync(msg.Id);
                    break;
                default:
                    _logger.LogWarning("Inbox: unknown message action {Action}", action);
                    await _database.MarkMessageReadAsync(msg.Id);
                    break;
            }

            _logger.LogInformation("Inbox: {Action} on a {Type} message", action, msg.Type);
            return Ok();
        }

        [HttpDelete("inbox/details/{id}")]
        [HttpDelete("inbox/{id:guid}")]
        public async Task<IActionResult> Delete(string zuneTag, string id)
        {
            var (member, msg) = await GetOwnMessage(zuneTag, id);
            if (member == null)
                return Unauthorized();
            if (msg != null)
                await _database.DeleteMessageAsync(msg.Id);
            return Ok();
        }

        // ---- Helpers ----

        private static string InboxBase(string locale) =>
            string.IsNullOrEmpty(locale) ? "https://inbox.zune.net" : $"https://inbox.zune.net/{locale}";

        private static string DetailsUrl(string locale, string zuneTag, Guid id) =>
            $"{InboxBase(locale)}/messaging/{zuneTag}/inbox/details/{id}";

        /// <summary>The signed-in member, if the tag (or id) in the URL is theirs.</summary>
        private async Task<Member> GetAuthedMemberFor(string zuneTagOrId)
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

        private async Task<(Member, InboxMessage)> GetOwnMessage(string zuneTag, string id)
        {
            var member = await GetAuthedMemberFor(zuneTag);
            if (member == null)
                return (null, null);

            if (id.StartsWith(Message.ID_PREFIX))
                id = id[Message.ID_PREFIX.Length..];
            if (!Guid.TryParse(id, out var msgId))
                return (member, null);

            var msg = await _database.GetMessageAsync(msgId);
            return (member, msg?.RecipientId == member.Id ? msg : null);
        }
    }
}
