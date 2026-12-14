using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using System.Threading.Tasks;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using Zune.DB.Models;
using Zune.DB;
using Zune.Net.Middleware;
using Zune.Xml.Commerce;

namespace CommerceZuneNet.Controllers
{
    [Route("/{version}/{language}/account/{action=SignIn}")]
    [Route("/{language}/account/{action=SignIn}")]
    [ApiController]
    public class AccountController : ControllerBase
    {
        private readonly ZuneNetContext _database;
        private readonly ILogger<AccountController> _logger;
        public AccountController(ZuneNetContext database, ILogger<AccountController> logger)
        {
            _database = database;
            _logger = logger;
        }

        [HttpPost]
        public async Task<ActionResult<SignInResponse>> SignIn(SignInRequest request)
        {
            SignInResponse response;
            if (this.TryGetAuthedMember(out var member))
            {
                response = member.GetSignInResponse();
            }
            else
            {
                // Log what the client sent so token format mismatches are easy to spot.
                string auth = Request.Headers.Authorization.ToString();
                _logger.LogWarning("SignIn without a known token (Authorization scheme '{Scheme}', {Length} chars)",
                    auth.Split(' ')[0], auth.Length);

                // TODO: Work out the error response format
                response = new SignInResponse
                {
                    AccountState = new AccountState
                    {
                        SignInErrorCode = 0x80070057,
                    }
                };
                return Unauthorized(response);
            }

            return response;
        }

        // Account > Contact Information reads GetUserResponse/User. An empty response
        // makes the page fail with C00D11CD (80004005), so always send a User element.
        [HttpPost]
        public IActionResult User()
        {
            this.TryGetAuthedMember(out var member);
            return UserXml(member);
        }

        // Saving Contact Information posts an UpdateUserRequest with the edited User.
        [HttpPost]
        public async Task<IActionResult> Update()
        {
            if (!this.TryGetAuthedMember(out var member) || member == null)
                return Unauthorized();

            var user = (await ReadBodyAsync())?.Descendants(Ns + "User").FirstOrDefault();
            if (user != null)
            {
                var c = member.Contact ?? new ContactDetails();
                var contact = user.Element(Ns + "ContactInfo") ?? user;
                var address = contact.Element(Ns + "Address") ?? user.Element(Ns + "Address");
                c.FirstName = Value(contact, "FirstName") ?? c.FirstName;
                c.LastName = Value(contact, "LastName") ?? c.LastName;
                c.Phone = Value(contact, "Phone") ?? c.Phone;
                c.Mobile = Value(contact, "Mobile") ?? c.Mobile;
                c.Email = Value(user, "Email") ?? Value(contact, "Email") ?? c.Email;
                c.BirthDate = Value(user, "BirthDate") ?? Value(contact, "BirthDate") ?? c.BirthDate;
                c.CountryCode = Value(user, "CountryCode") ?? Value(address, "CountryCode") ?? c.CountryCode;
                if (address != null)
                {
                    c.Street1 = Value(address, "Street1");
                    c.Street2 = Value(address, "Street2");
                    c.City = Value(address, "City");
                    c.District = Value(address, "District");
                    c.State = Value(address, "State");
                    c.PostalCode = Value(address, "PostalCode");
                }
                ReadNewsLetter(user.Element(Ns + "NewsLetter"), c);
                member.Contact = c;
                if (Value(user, "Locale") is { } locale)
                    member.Locale = locale;
                await _database.UpdateAsync(member.Id, member);
            }

            return Xml(new XElement(Ns + "UpdateUserResponse"));
        }

        [HttpPost]
        public async Task<IActionResult> UpdateNewsLetter()
        {
            if (this.TryGetAuthedMember(out var member) && member != null)
            {
                var newsLetter = (await ReadBodyAsync())?.Descendants(Ns + "NewsLetter").FirstOrDefault();
                if (newsLetter != null)
                {
                    member.Contact ??= new ContactDetails();
                    ReadNewsLetter(newsLetter, member.Contact);
                    await _database.UpdateAsync(member.Id, member);
                }
            }
            return Xml(new XElement(Ns + "UpdateNewsLetterResponse"));
        }

        // Privacy settings aren't stored yet; accept them so the page doesn't fail.
        [HttpPost]
        public IActionResult UpdatePrivacySettings()
        {
            return Xml(new XElement(Ns + "UpdatePrivacySettingResponse"));
        }

        static readonly XNamespace Ns = Atom.Constants.ZUNE_COMMERCE_NAMESPACE;

        static string Value(XElement parent, string name)
        {
            var v = parent?.Element(Ns + name)?.Value;
            return string.IsNullOrWhiteSpace(v) ? null : v.Trim();
        }

        static void ReadNewsLetter(XElement newsLetter, ContactDetails c)
        {
            if (newsLetter == null) return;
            c.EmailFormat = Value(newsLetter, "EmailFormat") ?? c.EmailFormat;
            if (bool.TryParse(Value(newsLetter, "ZuneEmailFlag"), out var zune)) c.ZuneEmailFlag = zune;
            if (bool.TryParse(Value(newsLetter, "ZunePartnerEmailFlag"), out var partner)) c.ZunePartnerEmailFlag = partner;
        }

        async Task<XDocument> ReadBodyAsync()
        {
            Request.Body.Position = 0;
            using var reader = new StreamReader(Request.Body, leaveOpen: true);
            string body = await reader.ReadToEndAsync();
            try { return string.IsNullOrWhiteSpace(body) ? null : XDocument.Parse(body); }
            catch (System.Xml.XmlException) { return null; }
        }

        static IActionResult UserXml(Member member)
        {
            var c = member?.Contact ?? new ContactDetails();
            XElement E(string name, object value) => new(Ns + name, value ?? string.Empty);

            var user = new XElement(Ns + "User",
                E("Locale", member?.Locale ?? "en-US"),
                E("CountryCode", c.CountryCode ?? "US"),
                new XElement(Ns + "ContactInfo",
                    E("FirstName", c.FirstName),
                    E("LastName", c.LastName),
                    new XElement(Ns + "Address",
                        E("Street1", c.Street1),
                        E("Street2", c.Street2),
                        E("City", c.City),
                        E("District", c.District),
                        E("State", c.State),
                        E("PostalCode", c.PostalCode)),
                    E("Phone", c.Phone),
                    E("Mobile", c.Mobile)),
                E("BirthDate", c.BirthDate),
                E("Email", c.Email),
                E("Tag", member?.ZuneTag),
                new XElement(Ns + "NewsLetter",
                    E("EmailFormat", c.EmailFormat ?? "Html"),
                    E("ZuneEmailFlag", c.ZuneEmailFlag ? "true" : "false"),
                    E("ZunePartnerEmailFlag", c.ZunePartnerEmailFlag ? "true" : "false")));

            return Xml(new XElement(Ns + "GetUserResponse", user));
        }

        static IActionResult Xml(XElement root) => new ContentResult
        {
            Content = root.ToString(SaveOptions.DisableFormatting),
            ContentType = "application/xml; charset=utf-8",
            StatusCode = 200,
        };

        [HttpPost]
        public ActionResult<BalancesResponse> Balances()
        {
            // The member's own balance, which grows when a points bundle is bought.
            this.TryGetAuthedMember(out var member);
            return new BalancesResponse
            {
                Balances = new()
                {
                    PointsBalance = member?.PointsBalance ?? 0,
                    SongCreditBalance = member?.SongCreditBalance ?? 0,
                    SongCreditRenewalDate = member?.SongCreditRenewalDate
                }
            };
        }
    }
}
