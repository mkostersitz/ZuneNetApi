using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Xml.Linq;
using Zune.DB;
using Zune.Net.Middleware;
using Zune.Net.Music;
using Zune.Xml.Catalog;

namespace CommerceZuneNet.Controllers
{
    /// <summary>
    /// commerce.zune.net/v2/{lang}/asset/...: where the Zune software asks where to get
    /// media. A marketplace preview opens vnd.ms.zunecp://CP/?...&amp;TrackID={id}; the
    /// software reads the song's rights from catalog-ssl, takes the Preview right's
    /// mediaInstanceId and posts a LocationRequest here. ZuneService.dll reads
    /// LocationResponse/LocationOutputs/LocationOutput with InstanceID, OfferID, KeyID,
    /// DownloadUrl, DownloadAcknowledgementUrl, License, LicenseRight, IsDownloadable and
    /// IsLicenseAvailable, then plays DownloadUrl.
    /// </summary>
    [Route("/{version}/{language}/asset/{action}")]
    [Route("/{language}/asset/{action}")]
    [ApiController]
    public class AssetController : ControllerBase
    {
        static readonly XNamespace C = "http://schemas.zune.net/commerce/2009/01";
        private readonly ILogger<AssetController> _logger;
        private readonly ZuneNetContext _database;

        public AssetController(ILogger<AssetController> logger, ZuneNetContext database)
        {
            _logger = logger;
            _database = database;
        }

        /// <summary>
        /// Whose song this is: the signed-in member, or else the only member who bought it
        /// (in case the Zune software sends asset/location without its sign-in ticket).
        /// </summary>
        async Task<Guid> OwnerOfAsync(Guid songId)
        {
            if (this.TryGetAuthedMember(out var member) && member != null)
                return member.Id;
            var owners = await _database.GetAsync(m => m.MediaPurchases.Any(p => p.TrackId == songId));
            return owners.Count == 1 ? owners[0].Id : Guid.Empty;
        }

        [HttpPost]
        public async Task<IActionResult> Location(string language)
        {
            string body = await new StreamReader(Request.Body, Encoding.UTF8).ReadToEndAsync();
            _logger.LogInformation("asset/location: {Body}", body.Length > 4000 ? body[..4000] : body);

            var outputs = new XElement(C + "LocationOutputs");
            XDocument doc;
            try
            {
                doc = XDocument.Parse(body);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "asset/location: could not parse the request");
                return BadRequest();
            }

            foreach (var input in doc.Descendants().Where(e => e.Name.LocalName == "LocationInput"))
            {
                string instanceId = input.Elements().FirstOrDefault(e => e.Name.LocalName == "InstanceID")?.Value?.Trim();
                string right = input.Elements().FirstOrDefault(e => e.Name.LocalName == "LicenseRight")?.Value?.Trim();

                if (MediaOffers.TryDecode(instanceId, out var appId, out var appKind) && appKind == MediaOfferKind.AppInstance)
                {
                    // A Zune HD app (free, bought through billing/purchaseasset): the catalog
                    // serves its .zcp package.
                    string appUrl = $"http://catalog.zune.net/v3.2/en-US/apps/{appId}/package.zcp";
                    outputs.Add(new XElement(C + "LocationOutput",
                        new XElement(C + "InstanceID", instanceId),
                        new XElement(C + "OfferID", MediaOffers.Encode(appId, MediaOfferKind.AppPurchase)),
                        new XElement(C + "KeyID", ""),
                        new XElement(C + "DownloadUrl", appUrl),
                        new XElement(C + "DownloadAcknowledgementUrl", ""),
                        new XElement(C + "License", ""),
                        new XElement(C + "LicenseRight", string.IsNullOrEmpty(right) ? "Purchase" : right),
                        new XElement(C + "IsDownloadable", "true"),
                        new XElement(C + "IsLicenseAvailable", "false")));
                    _logger.LogInformation("asset/location: app {App} at {Url}", appId, appUrl);
                    continue;
                }

                string locale = string.IsNullOrEmpty(language) ? "en-US" : language;

                if (MediaOffers.TryDecode(instanceId, out var songId, out var songKind) && songKind == MediaOfferKind.TrackInstance)
                {
                    // A bought song (billing/purchaseasset, then this with LicenseRight
                    // Purchase): the catalog serves the server owner's own copy of it as a
                    // DRM-free MP3 (docs/protocol/music-downloads.md).
                    string songUrl = $"http://catalog.zune.net/v3.2/{locale}/music/track/{songId}/song.mp3";
                    // A member with a linked OneDrive gets a ticket, so the catalog can fall
                    // back to their OneDrive copy when the server's music folder lacks the song.
                    if (FederationMusicClient.IsConfigured)
                    {
                        try
                        {
                            if (await FederationMusicClient.GetDownloadTicketAsync(await OwnerOfAsync(songId), songId) is { } ticket)
                                songUrl += "?od=" + Uri.EscapeDataString(ticket);
                        }
                        catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or OperationCanceledException or System.Text.Json.JsonException)
                        {
                            _logger.LogWarning(ex, "asset/location: Linked Accounts didn't answer; song {Track} without OneDrive", songId);
                        }
                    }
                    outputs.Add(new XElement(C + "LocationOutput",
                        new XElement(C + "InstanceID", instanceId),
                        new XElement(C + "OfferID", MediaOffers.Encode(songId, MediaOfferKind.TrackPurchase)),
                        new XElement(C + "KeyID", ""),
                        new XElement(C + "DownloadUrl", songUrl),
                        new XElement(C + "DownloadAcknowledgementUrl", ""),
                        new XElement(C + "License", ""),
                        new XElement(C + "LicenseRight", string.IsNullOrEmpty(right) ? "Purchase" : right),
                        new XElement(C + "IsDownloadable", "true"),
                        new XElement(C + "IsLicenseAvailable", "false")));
                    _logger.LogInformation("asset/location: song {Track} at {Url}", songId, songUrl);
                    continue;
                }

                if (!MediaOffers.TryDecode(instanceId, out var mbid, out var kind) || kind != MediaOfferKind.TrackPreview)
                {
                    _logger.LogWarning("asset/location: no media for instance {Instance} ({Right})", instanceId, right);
                    continue;
                }

                string url = $"http://catalog.zune.net/v3.2/{locale}/music/track/{mbid}/preview.mp3";
                outputs.Add(new XElement(C + "LocationOutput",
                    new XElement(C + "InstanceID", instanceId),
                    new XElement(C + "OfferID", MediaOffers.Encode(mbid, MediaOfferKind.TrackPreview)),
                    new XElement(C + "KeyID", ""),
                    new XElement(C + "DownloadUrl", url),
                    new XElement(C + "DownloadAcknowledgementUrl", ""),
                    new XElement(C + "License", ""),
                    new XElement(C + "LicenseRight", string.IsNullOrEmpty(right) ? "Preview" : right),
                    new XElement(C + "IsDownloadable", "true"),
                    new XElement(C + "IsLicenseAvailable", "false")));
                _logger.LogInformation("asset/location: preview of {Track} at {Url}", mbid, url);
            }

            var response = new XDocument(new XDeclaration("1.0", "utf-8", null),
                new XElement(C + "LocationResponse", outputs));
            return Content(response.Declaration + response.ToString(SaveOptions.DisableFormatting),
                "application/xml; charset=utf-8", Encoding.UTF8);
        }

        // Reports while a stream plays. Answer with a token and how long to wait before the
        // next report, the fields ZuneService.dll reads.
        [HttpPost]
        public async Task<IActionResult> StreamingReport()
        {
            string body = await new StreamReader(Request.Body, Encoding.UTF8).ReadToEndAsync();
            _logger.LogInformation("asset/streamingReport: {Body}", body.Length > 2000 ? body[..2000] : body);
            var response = new XElement(C + "StreamingReportResponse",
                new XElement(C + "StreamingToken", Guid.NewGuid()),
                new XElement(C + "SecondsBeforeNextReport", 600),
                new XElement(C + "ConsecutiveNonResponsesAllowed", 100));
            return Content("<?xml version=\"1.0\" encoding=\"utf-8\"?>" + response.ToString(SaveOptions.DisableFormatting),
                "application/xml; charset=utf-8", Encoding.UTF8);
        }
    }
}
