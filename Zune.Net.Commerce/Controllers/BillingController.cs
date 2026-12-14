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

        [HttpPost]
        public ActionResult<Feed> PurchaseHistory()
        {
            return new Feed
            {
                Entries =
                {
                    new Entry
                    {
                        Id = "06d4ec5e-a1b2-4895-9a09-ca3e8451bcc7",
                        Content = "Purchased something from Chuck Berry",
                        Links =
                        {
                            new("http://catalog.zune.net/v3.2/en-US/music/album/06d4ec5e-a1b2-4895-9a09-ca3e8451bcc7")
                        },
                        Title = "Oh Baby Doll / Lajaunda (espanol)"
                    }
                }
            };
        }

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

        [HttpPost]
        public ActionResult<EnumeratePointsBundlesResponse> EnumeratePointsBundles()
        {
            var id = Guid.NewGuid().ToString();
            return new EnumeratePointsBundlesResponse
            {
                PointsBundleOffers = new()
                {
                    new()
                    {
                        OfferId = id,
                        OfferName = "Some streaming service",
                        IsTrial = false,
                        WholePrice = 800,
                        FractionalPrice = 10,
                        NumPoints = 800,
                        PriceText = "800pt",
                        TaxType = "VAT",
                        UserIsSubscribed = false,

                        Media = id,
                        PromoPoints = 900,
                        Subscription = false,
                        Trial = false,
                    }
                }
            };
        }
    }
}
