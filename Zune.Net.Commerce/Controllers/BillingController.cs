using Atom.Xml;
using Microsoft.AspNetCore.Mvc;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Xml.Linq;
using Zune.DB.Models;
using Zune.Net.Middleware;
using System.Security.Cryptography;
using System.Text;
using Zune.DB;
using Zune.Xml.Commerce;
using Zune.Net.Helpers;
using Zune.Xml.Catalog;

namespace CommerceZuneNet.Controllers
{
    [Route("/{version}/{language}/billing/{action}")]
    [Route("/{language}/billing/{action}")]
    [ApiController]
    public class BillingController : ControllerBase
    {
        private readonly ZuneNetContext _database;
        public BillingController(ZuneNetContext database)
        {
            _database = database;
        }

        // Purchase history, one media type at a time (mediaTypeOrCategory = Track, Video,
        // Movie, ...). Songs come from the member's own simulated purchases; the other
        // media types can't be bought here yet, so they are empty. Points bundles are not
        // media: they are listed only when no type is given or "PointsBundle" is asked for.
        [HttpPost]
        public async Task<IActionResult> PurchaseHistory([FromQuery] string mediaTypeOrCategory = null)
        {
            this.TryGetAuthedMember(out var member);

            if (string.Equals(mediaTypeOrCategory, "Track", StringComparison.OrdinalIgnoreCase))
                return await TrackPurchaseHistory(member);

            var feed = new XElement(A + "feed",
                new XAttribute(XNamespace.Xmlns + "a", A.NamespaceName),
                new XElement(A + "title", new XAttribute("type", "text"), "Purchase History"),
                new XElement(A + "id", "purchaseHistory"),
                new XElement(A + "updated", XmlDate(DateTime.UtcNow)));

            bool wantsPoints = string.IsNullOrEmpty(mediaTypeOrCategory)
                || mediaTypeOrCategory.Equals("PointsBundle", StringComparison.OrdinalIgnoreCase);
            if (wantsPoints && member?.PointsPurchases != null)
            {
                foreach (var p in member.PointsPurchases.OrderByDescending(p => p.PurchaseDate))
                {
                    feed.Add(new XElement(A + "entry",
                        new XElement(A + "title", new XAttribute("type", "text"), $"{p.Points} Microsoft Points"),
                        new XElement(A + "id", p.TransactionId),
                        new XElement(A + "updated", XmlDate(p.PurchaseDate)),
                        new XElement(A + "content", new XAttribute("type", "text"),
                            $"Bought {p.Points} Microsoft Points ({p.PriceText}, simulated)")));
                }
            }
            return AtomResult(feed);
        }

        // Songs bought, newest first, in the shape the Zune software's TrackPurchaseHistory
        // reads: the catalog track fields plus purchaseDate and mediaInstances/mediaInstance
        // (isDownloadable, licenseRight). isDownloadable is true so the app offers to
        // download the song again rather than to buy it again.
        async Task<IActionResult> TrackPurchaseHistory(Member member)
        {
            var purchases = (member?.MediaPurchases ?? new List<MediaPurchase>()).ToList();
            // Songs from the member's linked OneDrive that MusicBrainz identified are listed
            // too, so the Zune software offers to download them (from OneDrive, for 0 points).
            if (member != null && LinkedMedia.Enabled)
            {
                var have = new HashSet<Guid>(purchases.Select(p => p.TrackId));
                foreach (var song in await _database.ListMatchedOneDriveSongsAsync(member.Id))
                {
                    if (song.RecordingId is not { } id || !have.Add(id))
                        continue;
                    purchases.Add(new MediaPurchase
                    {
                        TrackId = id,
                        OfferId = MediaOffers.Encode(id, MediaOfferKind.TrackPurchase).ToString(),
                        Title = song.Title,
                        TrackNumber = song.TrackNumber,
                        Length = song.Duration,
                        ArtistId = song.ArtistId ?? Guid.Empty,
                        ArtistName = song.ArtistName ?? song.Artist,
                        AlbumId = song.ReleaseId ?? Guid.Empty,
                        AlbumTitle = song.ReleaseTitle ?? song.Album,
                        PurchaseDate = song.Indexed,
                        Source = OneDriveSource,
                    });
                }
            }
            purchases = purchases.OrderByDescending(p => p.PurchaseDate).ToList();
            var feed = new XElement(A + "feed",
                new XAttribute(XNamespace.Xmlns + "a", A.NamespaceName),
                new XElement(A + "title", new XAttribute("type", "text"), "Purchase History"),
                new XElement(A + "id", "purchaseHistory"),
                new XElement(A + "updated", XmlDate(purchases.FirstOrDefault()?.PurchaseDate ?? DateTime.UtcNow)));

            foreach (var p in purchases)
            {
                var entry = new XElement(A + "entry",
                    new XElement(A + "title", new XAttribute("type", "text"), p.Title ?? "Unknown song"),
                    new XElement(A + "id", "urn:uuid:" + p.TrackId),
                    new XElement(A + "updated", XmlDate(p.PurchaseDate)),
                    new XElement(A + "primaryArtist",
                        new XElement(A + "id", "urn:uuid:" + p.ArtistId),
                        new XElement(A + "name", p.ArtistName ?? string.Empty)),
                    new XElement(A + "trackNumber", p.TrackNumber),
                    new XElement(A + "length", System.Xml.XmlConvert.ToString(p.Length)),
                    new XElement(A + "purchaseDate", XmlDate(p.PurchaseDate)),
                    new XElement(A + "mediaInstances",
                        new XElement(A + "mediaInstance",
                            new XElement(A + "id", "urn:uuid:" + MediaOffers.Encode(p.TrackId, MediaOfferKind.TrackInstance)),
                            new XElement(A + "isDownloadable", "true"),
                            new XElement(A + "licenseRight", "Purchase"),
                            new XElement(A + "audioEncoding", "MP3"))));
                if (p.AlbumId != Guid.Empty)
                {
                    entry.Add(new XElement(A + "album",
                        new XElement(A + "id", "urn:uuid:" + p.AlbumId),
                        new XElement(A + "title", p.AlbumTitle ?? string.Empty),
                        new XElement(A + "primaryArtist",
                            new XElement(A + "id", "urn:uuid:" + p.ArtistId),
                            new XElement(A + "name", p.ArtistName ?? string.Empty))));
                }
                feed.Add(entry);
            }
            return AtomResult(feed);
        }

        static readonly XNamespace A = Atom.Constants.ATOM_NAMESPACE;

        static string XmlDate(DateTime d) =>
            System.Xml.XmlConvert.ToString(DateTime.SpecifyKind(d, DateTimeKind.Utc), System.Xml.XmlDateTimeSerializationMode.Utc);

        static IActionResult AtomResult(XElement feed) => new ContentResult
        {
            Content = feed.ToString(SaveOptions.DisableFormatting),
            ContentType = "application/atom+xml; charset=utf-8",
            StatusCode = 200,
        };

        // Account > Billing in the Zune software lists the saved credit cards. Nothing is
        // stored here, so it gets an empty list instead of a 404.
        [HttpPost]
        public IActionResult GetCreditCards()
        {
            this.TryGetAuthedMember(out var member);
            var cards = new XElement(Ns + "CreditCards");
            foreach (var card in member?.CreditCards ?? new List<StoredCreditCard>())
            {
                cards.Add(new XElement(Ns + "ZuneCreditCard",
                    E("PaymentId", card.PaymentId),
                    E("CardType", card.CardType),
                    E("AccountHolderName", card.AccountHolderName),
                    E("AccountNumber", "************" + (card.LastFourDigits ?? "0000")),
                    E("ExpirationDate", card.ExpirationDate),
                    new XElement(Ns + "Address",
                        E("Street1", card.Street1),
                        E("Street2", card.Street2),
                        E("City", card.City),
                        E("District", card.District),
                        E("State", card.State),
                        E("PostalCode", card.PostalCode)),
                    E("PhoneNumber", card.PhoneNumber)));
            }
            return Xml(new XElement(Ns + "GetCreditCardResponse", cards));
        }

        // Before adding a card the Zune software fetches a public key (GetKeyRequest with a
        // KeyIdentifier) and encrypts the card number with it. ZuneService.dll turns the
        // PublicKey text into bytes two hex digits at a time and passes them to CryptImportKey
        // (PROV_RSA_AES), so it is a hex-encoded PUBLICKEYBLOB. Base64 fails with NTE_BAD_VER.
        // The key lives only in memory: card numbers are never kept, so nothing needs it later.
        static readonly RSA s_cardKey = RSA.Create(2048);

        // The client skips the first 44 characters of PublicKey before decoding the blob
        // (seen by tracing its CryptImportKey call), and echoes a 32-character key id plus
        // "540004000000" at the start of the encrypted card number. Send the same layout.
        const string KeyPrefix = "5A554E45534552564552434152443031" + "540004000000"; // 32-char id + marker


        [HttpPost]
        public IActionResult GetKey()
        {
            return Xml(new XElement(Ns + "GetKeyResponse",
                new XElement(Ns + "PublicKey", KeyPrefix + Convert.ToHexString(PublicKeyBlob(s_cardKey)))));
        }

        // Adding a card: keep only what Account > Billing shows (type, holder, last four
        // digits, expiry, billing address) and answer with a new payment instrument id.
        // The card number and security code are discarded. Nothing is charged.
        [HttpPost]
        public Task<IActionResult> AddCreditCard() => AddCard("AddCreditCardResponse");

        [HttpPost]
        public Task<IActionResult> AddCreditCardEx() => AddCard("AddCreditCardExResponse");

        [HttpPost]
        public IActionResult ValidateCreditCard() => Xml(new XElement(Ns + "ValidateCreditCardResponse"));

        [HttpPost]
        public IActionResult ValidateCreditCardEx() => Xml(new XElement(Ns + "ValidateCreditCardExResponse"));

        async Task<IActionResult> AddCard(string responseName)
        {
            string paymentId = Guid.NewGuid().ToString();
            var cc = (await ReadBodyAsync())?.Descendants(Ns + "CreditCard").FirstOrDefault();
            if (cc != null && this.TryGetAuthedMember(out var member) && member != null)
            {
                var address = cc.Element(Ns + "Address") ?? cc.Parent?.Element(Ns + "Address");
                var card = new StoredCreditCard
                {
                    PaymentId = paymentId,
                    CardType = Value(cc, "CardType"),
                    AccountHolderName = Value(cc, "AccountHolderName"),
                    ExpirationDate = Value(cc, "ExpirationDate"),
                    LastFourDigits = LastFour(Value(cc, "AccountNumber")),
                    Street1 = Value(address, "Street1"),
                    Street2 = Value(address, "Street2"),
                    City = Value(address, "City"),
                    District = Value(address, "District"),
                    State = Value(address, "State"),
                    PostalCode = Value(address, "PostalCode"),
                    PhoneNumber = Value(cc, "PhoneNumber") ?? Value(cc.Parent, "PhoneNumber"),
                };
                member.CreditCards ??= new List<StoredCreditCard>();
                member.CreditCards.Add(card);
                await _database.UpdateAsync(member.Id, member);
            }
            return Xml(new XElement(Ns + responseName, new XElement(Ns + "PaymentInstrumentID", paymentId)));
        }

        // The number arrives either in clear or, from ZuneService.dll, as hex text holding a
        // CryptoAPI SIMPLEBLOB (an AES-192 session key encrypted with the GetKey RSA key,
        // little-endian, PKCS#1 v1.5), each part preceded by its 4-byte little-endian length,
        // followed by the length and AES-CBC (zero IV, PKCS#7) encryption of the UTF-16 number.
        // Only the last four digits are returned; everything else is dropped here.
        static string LastFour(string accountNumber)
        {
            if (string.IsNullOrEmpty(accountNumber)) return null;
            if (accountNumber.Length is >= 12 and <= 19 && accountNumber.All(char.IsDigit))
                return accountNumber[^4..];
            byte[] plain = null;
            try
            {
                // SIMPLEBLOB header: bType 1, version 2, reserved 0, CALG_AES_* (0x660e-0x6610)
                var m = System.Text.RegularExpressions.Regex.Match(accountNumber, "01020000(0[Ee]|0[Ff]|10)660000", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                if (!m.Success || m.Index < 8 || m.Index % 2 != 0) return null;
                byte[] data = Convert.FromHexString(accountNumber[(m.Index - 8)..]);
                int blobLen = BitConverter.ToInt32(data, 0);
                if (blobLen < 12 + 64 || 4 + blobLen + 4 > data.Length) return null;
                byte[] encryptedKey = data[(4 + 12)..(4 + blobLen)];
                Array.Reverse(encryptedKey);
                byte[] sessionKey = s_cardKey.Decrypt(encryptedKey, RSAEncryptionPadding.Pkcs1);

                int cipherLen = BitConverter.ToInt32(data, 4 + blobLen);
                int start = 4 + blobLen + 4;
                if (cipherLen <= 0 || start + cipherLen > data.Length) return null;
                using var aes = Aes.Create();
                aes.Key = sessionKey;
                plain = aes.DecryptCbc(data.AsSpan(start, cipherLen), new byte[16], PaddingMode.PKCS7);
                Array.Clear(sessionKey);
                string digits = new string(Encoding.Unicode.GetString(plain).Where(char.IsDigit).ToArray());
                return digits.Length >= 4 ? digits[^4..] : null;
            }
            catch (Exception ex) when (ex is FormatException or CryptographicException or ArgumentException) { return null; }
            finally { if (plain != null) Array.Clear(plain); }
        }

        static byte[] PublicKeyBlob(RSA rsa)
        {
            var p = rsa.ExportParameters(false);
            using var ms = new MemoryStream();
            using var w = new BinaryWriter(ms);
            w.Write((byte)0x06);              // PUBLICKEYBLOB
            w.Write((byte)0x02);              // CUR_BLOB_VERSION
            w.Write((ushort)0);
            w.Write(0x0000a400);              // CALG_RSA_KEYX
            w.Write(0x31415352);              // "RSA1"
            w.Write(p.Modulus.Length * 8);
            byte[] exp = new byte[4];
            for (int i = 0; i < p.Exponent.Length; i++)
                exp[i] = p.Exponent[p.Exponent.Length - 1 - i];
            w.Write(exp);
            byte[] modulus = (byte[])p.Modulus.Clone();
            Array.Reverse(modulus);           // CryptoAPI blobs are little-endian
            w.Write(modulus);
            return ms.ToArray();
        }

        static readonly XNamespace Ns = Atom.Constants.ZUNE_COMMERCE_NAMESPACE;

        static XElement E(string name, string value) => new(Ns + name, value ?? string.Empty);

        static string Value(XElement parent, string name)
        {
            var v = parent?.Element(Ns + name)?.Value;
            return string.IsNullOrWhiteSpace(v) ? null : v.Trim();
        }

        async Task<XDocument> ReadBodyAsync()
        {
            Request.Body.Position = 0;
            using var reader = new StreamReader(Request.Body, leaveOpen: true);
            string body = await reader.ReadToEndAsync();
            try { return string.IsNullOrWhiteSpace(body) ? null : XDocument.Parse(body.Trim()); }
            catch (System.Xml.XmlException) { return null; }
        }

        static IActionResult Xml(XElement root) => new ContentResult
        {
            Content = root.ToString(SaveOptions.DisableFormatting),
            ContentType = "application/xml; charset=utf-8",
            StatusCode = 200,
        };

        // Zune Pass offers: none can be bought any more.
        [HttpPost]
        public ActionResult<EnumerateSubscriptionsResponse> EnumerateSubscriptionOffers()
        {
            return new EnumerateSubscriptionsResponse();
        }

        // The points bundles on sale. The Zune software reads OfferId as a number (a GUID
        // came back as its leading digits), so the ids are the bundle sizes. Prices follow
        // the old US rate of 80 points to the dollar.
        static readonly (int Points, int Dollars, int Cents)[] s_pointsBundles =
        {
            (400, 5, 0),
            (800, 10, 0),
            (1600, 20, 0),
            (4000, 50, 0),
            (6000, 75, 0),
        };

        static string PriceText(int dollars, int cents) => $"${dollars}.{cents:00}";

        [HttpPost]
        public ActionResult<EnumeratePointsBundlesResponse> EnumeratePointsBundles()
        {
            return new EnumeratePointsBundlesResponse
            {
                PointsBundleOffers = s_pointsBundles.Select(b => new PointsBundleOffer
                {
                    OfferId = b.Points.ToString(),
                    OfferName = $"{b.Points} Microsoft Points",
                    IsTrial = false,
                    WholePrice = b.Dollars,
                    FractionalPrice = b.Cents,
                    NumPoints = b.Points,
                    PriceText = PriceText(b.Dollars, b.Cents),
                    TaxType = "VAT",
                    UserIsSubscribed = false,

                    Media = b.Points.ToString(),
                    PromoPoints = 0,
                    Subscription = false,
                    Trial = false,
                }).ToList()
            };
        }

        // Buying a points bundle (BillingPurchaseRequest with Offer/OfferID and
        // PaymentInfo/PaymentInstrumentID from the add-card wizard). The purchase is
        // simulated: nothing is charged anywhere, the points are added to the member's
        // balance and the purchase is recorded for purchase history.
        [HttpPost]
        public async Task<IActionResult> PurchasePointsBundle()
        {
            if (!this.TryGetAuthedMember(out var member) || member == null)
                return Unauthorized();

            var body = await ReadBodyAsync();
            string offerId = body?.Descendants(Ns + "OfferID").FirstOrDefault()?.Value?.Trim();
            var bundle = s_pointsBundles.FirstOrDefault(b => b.Points.ToString() == offerId);
            if (bundle.Points == 0)
                return BadRequest();

            var purchase = new PointsPurchase
            {
                TransactionId = Guid.NewGuid().ToString(),
                OfferId = offerId,
                Points = bundle.Points,
                PriceText = PriceText(bundle.Dollars, bundle.Cents),
                PaymentInstrumentId = body.Descendants(Ns + "PaymentInstrumentID").FirstOrDefault()?.Value?.Trim(),
                PurchaseDate = DateTime.UtcNow,
            };
            member.PointsBalance += bundle.Points;
            member.PointsPurchases ??= new List<PointsPurchase>();
            member.PointsPurchases.Add(purchase);
            await _database.UpdateAsync(member.Id, member);

            // ZuneService.dll looks for a "billingPurchaseResponse" element.
            return Xml(new XElement(Ns + "billingPurchaseResponse",
                E("TransactionID", purchase.TransactionId),
                new XElement(Ns + "Balances",
                    E("PointsBalance", member.PointsBalance.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                    E("SongCreditBalance", member.SongCreditBalance.ToString(System.Globalization.CultureInfo.InvariantCulture)))));
        }

        // Buying songs and albums with points (PurchaseRequest: Offers/Offer with OfferID
        // and ExpectedPrice, PaymentInfo). The offer ids come from the catalog rights and
        // name the song or album (MediaOffers). The purchase is simulated: the points come
        // off the member's balance and each song is recorded for purchase history. A song
        // bought before is not charged again.
        [HttpPost]
        public async Task<IActionResult> PurchaseAsset()
        {
            if (!this.TryGetAuthedMember(out var member) || member == null)
                return Unauthorized();

            var body = await ReadBodyAsync();
            var offerIds = body?.Descendants(Ns + "Offer")
                .Select(o => o.Element(Ns + "OfferID")?.Value?.Trim())
                .Where(id => !string.IsNullOrEmpty(id))
                .ToList() ?? new List<string>();
            if (offerIds.Count == 0)
                return PurchaseError(400, "No offers in the purchase request.");

            member.MediaPurchases ??= new List<MediaPurchase>();
            var owned = new HashSet<Guid>(member.MediaPurchases.Select(p => p.TrackId));
            string transactionId = Guid.NewGuid().ToString();
            var now = DateTime.UtcNow;
            var bought = new List<MediaPurchase>();
            int total = 0;

            foreach (var offerId in offerIds)
            {
                if (!MediaOffers.TryDecode(offerId, out var mediaId, out var kind))
                    return PurchaseError(400, $"Unknown offer {offerId}.");

                if (kind == MediaOfferKind.TrackPurchase)
                {
                    if (owned.Contains(mediaId) || bought.Any(b => b.TrackId == mediaId))
                        continue;
                    var track = await LookupAsync(() => MusicBrainz.GetTrackByMBID(mediaId));
                    var purchase = FromTrack(track, mediaId, offerId, transactionId, now);
                    bool onOneDrive = await OnOneDriveAsync(member, mediaId, track, null);
                    purchase.Points = onOneDrive ? 0 : MediaOffers.TrackPoints;
                    purchase.Source = onOneDrive ? OneDriveSource : null;
                    bought.Add(purchase);
                    total += purchase.Points;
                }
                else if (kind == MediaOfferKind.AlbumPurchase)
                {
                    var album = await LookupAsync(() => MusicBrainz.GetAlbumByMBID(mediaId));
                    var tracks = album?.Tracks ?? new List<Zune.Xml.Catalog.Track>();
                    int albumPoints = MediaOffers.AlbumPoints(tracks.Count);
                    var newTracks = new List<MediaPurchase>();
                    foreach (var t in tracks)
                    {
                        if (!Guid.TryParse(t.Id, out var trackId) || owned.Contains(trackId) || bought.Any(b => b.TrackId == trackId))
                            continue;
                        var purchase = FromTrack(t, trackId, offerId, transactionId, now);
                        purchase.AlbumId = mediaId;
                        purchase.AlbumTitle = album.Title?.Value;
                        if (purchase.ArtistId == Guid.Empty && album.PrimaryArtist != null)
                        {
                            purchase.ArtistId = album.PrimaryArtist.Id;
                            purchase.ArtistName = album.PrimaryArtist.Title;
                        }
                        purchase.BoughtAsAlbum = true;
                        if (await OnOneDriveAsync(member, trackId, t, album.PrimaryArtist?.Title))
                            purchase.Source = OneDriveSource;
                        newTracks.Add(purchase);
                    }
                    if (newTracks.Count == 0)
                        continue;
                    // Owning some songs already (bought here, or in the member's OneDrive)
                    // lowers the album price to the remaining songs.
                    var payFor = newTracks.Where(p => p.Source != OneDriveSource).ToList();
                    int points = payFor.Count == tracks.Count
                        ? albumPoints
                        : Math.Min(albumPoints, payFor.Count * MediaOffers.TrackPoints);
                    for (int i = 0; i < payFor.Count; i++)
                        payFor[i].Points = points / payFor.Count + (i < points % payFor.Count ? 1 : 0);
                    bought.AddRange(newTracks);
                    total += points;
                }
                else if (kind == MediaOfferKind.AppPurchase)
                {
                    // Zune HD apps are free and can be downloaded again any time: nothing to
                    // charge or record. asset/location then hands out the package.
                }
                else
                {
                    return PurchaseError(400, $"Offer {offerId} can't be bought.");
                }
            }

            if (total > member.PointsBalance)
                return PurchaseError(402, "Not enough Microsoft Points.");

            member.PointsBalance -= total;
            member.MediaPurchases.AddRange(bought);
            if (bought.Count > 0)
                await _database.UpdateAsync(member.Id, member);

            return Xml(new XElement(Ns + "PurchaseResponse",
                E("TransactionID", transactionId),
                new XElement(Ns + "Balances",
                    E("PointsBalance", member.PointsBalance.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                    E("SongCreditBalance", member.SongCreditBalance.ToString(System.Globalization.CultureInfo.InvariantCulture)))));
        }

        // Before the purchase dialog offers a song, ZuneService.dll asks which of the selected
        // items were bought before: AcquisitionInfoRequest with one AcquisitionInfoInput per
        // item, holding the InstanceID (mediaInstanceId) of the item's Purchase right. A 404
        // here makes the dialog say "None of the selected items is available for purchase".
        // The client reads AcquisitionInfoResponse/AcquisitionInfoOutputs/AcquisitionInfoOutput;
        // only songs this account already owns are listed, so everything else can be bought.
        [HttpPost]
        public async Task<IActionResult> VerifyPastPurchase()
        {
            this.TryGetAuthedMember(out var member);
            var body = await ReadBodyAsync();
            var owned = (member?.MediaPurchases ?? new List<MediaPurchase>())
                .GroupBy(p => p.TrackId).ToDictionary(g => g.Key, g => g.First());

            var outputs = new XElement(Ns + "AcquisitionInfoOutputs");
            foreach (var input in body?.Descendants(Ns + "AcquisitionInfoInput") ?? Enumerable.Empty<XElement>())
            {
                string instanceId = input.Element(Ns + "InstanceID")?.Value?.Trim();
                if (!MediaOffers.TryDecode(instanceId, out var mediaId, out var kind) || kind != MediaOfferKind.TrackInstance)
                    continue;
                string ownedOffer = owned.TryGetValue(mediaId, out var purchase) ? purchase.OfferId : null;
                // Songs in the member's linked OneDrive count as owned too.
                if (ownedOffer == null && member != null && LinkedMedia.Enabled
                    && await _database.GetOneDriveSongByRecordingAsync(member.Id, mediaId) != null)
                    ownedOffer = MediaOffers.Encode(mediaId, MediaOfferKind.TrackPurchase).ToString();
                if (ownedOffer == null)
                    continue;
                outputs.Add(new XElement(Ns + "AcquisitionInfoOutput",
                    E("InstanceID", instanceId),
                    E("OfferID", ownedOffer),
                    E("LicenseRight", "Purchase"),
                    E("IsDownloadable", "true")));
            }
            return Xml(new XElement(Ns + "AcquisitionInfoResponse", outputs));
        }

        static MediaPurchase FromTrack(Zune.Xml.Catalog.Track track, Guid trackId, string offerId, string transactionId, DateTime when) => new()
        {
            TransactionId = transactionId,
            OfferId = offerId,
            TrackId = trackId,
            Title = track?.Title?.Value,
            TrackNumber = track?.TrackNumber ?? 0,
            Length = track != null ? (TimeSpan)track.Duration : TimeSpan.Zero,
            ArtistId = track?.PrimaryArtist?.Id ?? Guid.Empty,
            ArtistName = track?.PrimaryArtist?.Title,
            AlbumId = track?.Album?.Id ?? Guid.Empty,
            AlbumTitle = track?.Album?.Title,
            PurchaseDate = when,
        };

        const string OneDriveSource = "onedrive";

        /// <summary>
        /// Whether the member already has this song in their linked OneDrive: identified as
        /// this recording, or the same artist and title (how the download is matched).
        /// </summary>
        async Task<bool> OnOneDriveAsync(Member member, Guid trackId, Zune.Xml.Catalog.Track track, string fallbackArtist)
        {
            if (!LinkedMedia.Enabled)
                return false;
            try
            {
                if (await _database.GetOneDriveSongByRecordingAsync(member.Id, trackId) != null)
                    return true;
                if (track?.Title?.Value is not { } title)
                    return false;
                return await _database.FindOneDriveSongAsync(member.Id, track.PrimaryArtist?.Title ?? fallbackArtist,
                    title, track.Album?.Title, (TimeSpan)track.Duration) != null;
            }
            catch (MongoDB.Driver.MongoException)
            {
                return false;
            }
        }

        // Song and album names come from MusicBrainz, as in the catalog. A failed lookup
        // still lets the purchase go through; history then shows the song without names.
        static async Task<T> LookupAsync<T>(Func<T> lookup) where T : class
        {
            try { return await Task.Run(lookup); }
            catch (Exception) { return null; }
        }

        // ZuneService.dll reads errors from <Response>/Error/ErrorCode and Description.
        static IActionResult PurchaseError(int status, string description) => new ContentResult
        {
            Content = new XElement(Ns + "PurchaseResponse",
                new XElement(Ns + "Error",
                    E("ErrorCode", "0x80070057"),
                    E("Description", description))).ToString(SaveOptions.DisableFormatting),
            ContentType = "application/xml; charset=utf-8",
            StatusCode = status,
        };
    }
}
