using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using Zune.DB.Models;

namespace Zune.Net.Login.Sts
{
    /// <summary>A token issued for one <see cref="RequestedToken"/>.</summary>
    public record IssuedToken(RequestedToken Request, int Index, bool IsLegacy, string Token, string? ProofKey);

    /// <summary>
    /// Writes RST2.srf responses in the shape login.live.com used for IDCRL clients:
    /// a psf:pp header describing the account, then one RequestSecurityTokenResponse
    /// per requested service. Passport.NET/tb gets a legacy (EncryptedData) DA token,
    /// everything else gets a compact "t=...&amp;p=" token.
    /// </summary>
    public static class RstResponseWriter
    {
        const string PSF = "http://schemas.microsoft.com/Passport/SoapServices/SOAPFault";
        const string WSSE = "http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-wssecurity-secext-1.0.xsd";
        const string WSU = "http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-wssecurity-utility-1.0.xsd";
        const string WST = "http://schemas.xmlsoap.org/ws/2005/02/trust";
        const string WSP = "http://schemas.xmlsoap.org/ws/2004/09/policy";
        const string WSA = "http://www.w3.org/2005/08/addressing";
        const string XENC = "http://www.w3.org/2001/04/xmlenc#";
        const string DS = "http://www.w3.org/2000/09/xmldsig#";

        public const string LegacyAddress = "http://Passport.NET/tb";

        public const string AuthStateSuccess = "0x48803";
        public const string AuthStateFailure = "0x80048800";
        /// <summary>PPCRL_REQUEST_E_BAD_MEMBER_NAME_OR_PASSWORD</summary>
        public const string ErrorBadPassword = "0x80048821";
        /// <summary>PPCRL_REQUEST_E_INVALID_MEMBER_NAME</summary>
        public const string ErrorBadMemberName = "0x80048823";

        public static string Success(RstRequest req, LocalAccount account, IList<IssuedToken> tokens,
            DateTime now, TimeSpan lifetime, string configVersion, string remoteIp)
        {
            return Write(req, w =>
            {
                WriteHeader(w, req, now, lifetime, configVersion, AuthStateSuccess, "0x0", account, remoteIp);

                w.WriteStartElement("S", "Body", req.SoapNamespace);
                if (req.IsMultiple)
                {
                    w.WriteStartElement("wst", "RequestSecurityTokenResponseCollection", WST);
                    w.WriteAttributeString("xmlns", "saml", null, "urn:oasis:names:tc:SAML:1.0:assertion");
                    w.WriteAttributeString("xmlns", "wsp", null, WSP);
                }

                int legacyIndex = 0;
                foreach (var token in tokens)
                {
                    w.WriteStartElement("wst", "RequestSecurityTokenResponse", WST);
                    if (!req.IsMultiple)
                        w.WriteAttributeString("xmlns", "wsp", null, WSP);
                    w.WriteElementString("wst", "TokenType", WST, token.IsLegacy ? "urn:passport:legacy" : "urn:passport:compact");

                    w.WriteStartElement("wsp", "AppliesTo", WSP);
                    w.WriteStartElement("wsa", "EndpointReference", WSA);
                    w.WriteElementString("wsa", "Address", WSA, token.Request.Address);
                    w.WriteEndElement();
                    w.WriteEndElement();

                    w.WriteStartElement("wst", "Lifetime", WST);
                    w.WriteElementString("wsu", "Created", WSU, Iso(now));
                    w.WriteElementString("wsu", "Expires", WSU, Iso(now + lifetime));
                    w.WriteEndElement();

                    string refId;
                    w.WriteStartElement("wst", "RequestedSecurityToken", WST);
                    if (token.IsLegacy)
                    {
                        refId = "BinaryDAToken" + legacyIndex++;
                        _ = refId;
                        w.WriteStartElement("EncryptedData", XENC);
                        w.WriteAttributeString("Id", refId);
                        w.WriteAttributeString("Type", "http://www.w3.org/2001/04/xmlenc#Element");
                        w.WriteStartElement("EncryptionMethod", XENC);
                        w.WriteAttributeString("Algorithm", "http://www.w3.org/2001/04/xmlenc#tripledes-cbc");
                        w.WriteEndElement();
                        w.WriteStartElement("ds", "KeyInfo", DS);
                        w.WriteElementString("ds", "KeyName", DS, "http://Passport.NET/STS");
                        w.WriteEndElement();
                        w.WriteStartElement("CipherData", XENC);
                        w.WriteElementString("CipherValue", XENC, token.Token);
                        w.WriteEndElement();
                        w.WriteEndElement();
                    }
                    else
                    {
                        refId = "Compact" + (token.Index + 1);
                        w.WriteStartElement("wsse", "BinarySecurityToken", WSSE);
                        w.WriteAttributeString("Id", refId);
                        w.WriteString($"t={token.Token}&p=");
                        w.WriteEndElement();
                    }
                    w.WriteEndElement(); // RequestedSecurityToken

                    // login.live.com (and Escargot, which IDCRL accepts) reference each token
                    // by the base64 SHA-1 of its value.
                    string tokenRef = Convert.ToBase64String(SHA1.HashData(Encoding.UTF8.GetBytes(token.Token)));
                    foreach (string refElement in new[] { "RequestedAttachedReference", "RequestedUnattachedReference" })
                    {
                        w.WriteStartElement("wst", refElement, WST);
                        w.WriteStartElement("wsse", "SecurityTokenReference", WSSE);
                        w.WriteStartElement("wsse", "Reference", WSSE);
                        w.WriteAttributeString("URI", tokenRef);
                        w.WriteEndElement();
                        w.WriteEndElement();
                        w.WriteEndElement();
                    }

                    if (token.ProofKey != null)
                    {
                        w.WriteStartElement("wst", "RequestedProofToken", WST);
                        w.WriteElementString("wst", "BinarySecret", WST, token.ProofKey);
                        w.WriteEndElement();
                    }

                    w.WriteEndElement(); // RequestSecurityTokenResponse
                }

                if (req.IsMultiple)
                    w.WriteEndElement(); // Collection
                w.WriteEndElement(); // Body
            });
        }

        public static string Fault(RstRequest req, DateTime now, string configVersion, string errorCode, string message)
        {
            return Write(req, w =>
            {
                WriteHeader(w, req, now, TimeSpan.FromMinutes(5), configVersion, AuthStateFailure, errorCode, null, null);

                bool soap12 = req.SoapNamespace == RstRequest.SoapNs12;
                w.WriteStartElement("S", "Body", req.SoapNamespace);
                w.WriteStartElement("S", "Fault", req.SoapNamespace);
                if (soap12)
                {
                    w.WriteStartElement("S", "Code", req.SoapNamespace);
                    w.WriteElementString("S", "Value", req.SoapNamespace, "S:Sender");
                    w.WriteStartElement("S", "Subcode", req.SoapNamespace);
                    w.WriteElementString("S", "Value", req.SoapNamespace, "wst:FailedAuthentication");
                    w.WriteEndElement();
                    w.WriteEndElement();
                    w.WriteStartElement("S", "Reason", req.SoapNamespace);
                    w.WriteStartElement("S", "Text", req.SoapNamespace);
                    w.WriteAttributeString("xml", "lang", null, "en-US");
                    w.WriteString("Authentication Failure");
                    w.WriteEndElement();
                    w.WriteEndElement();
                    w.WriteStartElement("S", "Detail", req.SoapNamespace);
                }
                else
                {
                    w.WriteElementString("faultcode", "wst:FailedAuthentication");
                    w.WriteElementString("faultstring", "Authentication Failure");
                    w.WriteStartElement("detail");
                }

                w.WriteStartElement("psf", "error", PSF);
                w.WriteElementString("psf", "value", PSF, errorCode);
                w.WriteStartElement("psf", "internalerror", PSF);
                w.WriteElementString("psf", "code", PSF, errorCode);
                w.WriteElementString("psf", "text", PSF, message);
                w.WriteEndElement();
                w.WriteEndElement();

                w.WriteEndElement(); // Detail
                w.WriteEndElement(); // Fault
                w.WriteEndElement(); // Body
            });
        }

        static void WriteHeader(XmlWriter w, RstRequest req, DateTime now, TimeSpan lifetime, string configVersion,
            string authState, string reqStatus, LocalAccount? account, string? remoteIp)
        {
            bool success = account != null;
            w.WriteStartElement("S", "Header", req.SoapNamespace);

            // Header layout follows login.live.com's RST2 responses as reproduced by
            // Escargot, whose responses msidcrl40 (IDCRL 5) is known to accept.
            if (success)
            {
                w.WriteStartElement("wsa", "Action", WSA);
                w.WriteAttributeString("wsu", "Id", WSU, "Action");
                w.WriteAttributeString("S", "mustUnderstand", req.SoapNamespace, "1");
                w.WriteString("http://schemas.xmlsoap.org/ws/2005/02/trust/RSTR/Issue");
                w.WriteEndElement();
                w.WriteStartElement("wsa", "To", WSA);
                w.WriteAttributeString("wsu", "Id", WSU, "To");
                w.WriteAttributeString("S", "mustUnderstand", req.SoapNamespace, "1");
                w.WriteString("http://schemas.xmlsoap.org/ws/2004/08/addressing/role/anonymous");
                w.WriteEndElement();
                w.WriteStartElement("wsse", "Security", WSSE);
                w.WriteAttributeString("S", "mustUnderstand", req.SoapNamespace, "1");
                w.WriteStartElement("wsu", "Timestamp", WSU);
                w.WriteAttributeString("wsu", "Id", WSU, "TS");
                w.WriteElementString("wsu", "Created", WSU, Iso(now));
                w.WriteElementString("wsu", "Expires", WSU, Iso(now + TimeSpan.FromMinutes(5)));
                w.WriteEndElement();
                w.WriteEndElement();
            }

            w.WriteStartElement("psf", "pp", PSF);
            w.WriteElementString("psf", "serverVersion", PSF, "1");
            if (success)
            {
                w.WriteElementString("psf", "PUID", PSF, account!.Puid);
                w.WriteElementString("psf", "configVersion", PSF, configVersion);
                w.WriteElementString("psf", "uiVersion", PSF, "3.100.2179.0");
                w.WriteElementString("psf", "mobileConfigVersion", PSF, "16.000.26208.0");
                w.WriteElementString("psf", "appDataVersion", PSF, "1");
            }
            w.WriteElementString("psf", "authstate", PSF, authState);
            w.WriteElementString("psf", "reqstatus", PSF, reqStatus);
            w.WriteStartElement("psf", "serverInfo", PSF);
            w.WriteAttributeString("Path", "Live1");
            w.WriteAttributeString("RollingUpgradeState", "ExclusiveNew");
            w.WriteAttributeString("LocVersion", "0");
            w.WriteAttributeString("ServerTime", Iso(now));
            if (!success)
                w.WriteAttributeString("BuildVersion", "16.0.28426.6");
            w.WriteString("ZUNEPPLOGN1A01 2017.09.28.12.44.07");
            w.WriteEndElement();
            w.WriteElementString("psf", "cookies", PSF, string.Empty);

            if (success)
            {
                string cid = account!.Cid.ToLowerInvariant();

                w.WriteStartElement("psf", "browserCookies", PSF);
                foreach (string domain in new[] { "msn.com", "live.com" })
                {
                    w.WriteStartElement("psf", "browserCookie", PSF);
                    w.WriteAttributeString("Name", "MH");
                    w.WriteAttributeString("URL", $"http://www.{domain}");
                    w.WriteString($"MSFT; path=/; domain=.{domain}; expires=Wed, 30-Dec-2037 16:00:00 GMT");
                    w.WriteEndElement();
                    w.WriteStartElement("psf", "browserCookie", PSF);
                    w.WriteAttributeString("Name", "MHW");
                    w.WriteAttributeString("URL", $"http://www.{domain}");
                    w.WriteString($"; path=/; domain=.{domain}; expires=Thu, 30-Oct-1980 16:00:00 GMT");
                    w.WriteEndElement();
                }
                w.WriteEndElement();

                w.WriteStartElement("psf", "credProperties", PSF);
                void Prop(string name, string value)
                {
                    w.WriteStartElement("psf", "credProperty", PSF);
                    w.WriteAttributeString("Name", name);
                    w.WriteString(value);
                    w.WriteEndElement();
                }
                Prop("MainBrandID", "MSFT");
                Prop("BrandIDList", string.Empty);
                Prop("IsWinLiveUser", "true");
                Prop("CID", cid);
                Prop("AuthMembername", account.UserName);
                Prop("Country", "US");
                Prop("Language", "1033");
                Prop("FirstName", "Zune");
                Prop("LastName", "User");
                Prop("ChildFlags", "00000001");
                Prop("Flags", "40100643");
                Prop("FlagsV2", "00000000");
                Prop("IP", remoteIp ?? string.Empty);
                Prop("AssociatedForStrongAuth", "0");
                w.WriteEndElement();

                w.WriteStartElement("psf", "extProperties", PSF);
                void Ext(string name, string value)
                {
                    w.WriteStartElement("psf", "extProperty", PSF);
                    w.WriteAttributeString("Name", name);
                    w.WriteString(value);
                    w.WriteEndElement();
                }
                Ext("LastUsedCredType", "1");
                Ext("WebCredType", "1");
                Ext("CID", cid);
                w.WriteEndElement();
            }

            w.WriteElementString("psf", "response", PSF, string.Empty);
            w.WriteEndElement(); // pp

            w.WriteEndElement(); // Header
        }

        static string Write(RstRequest req, Action<XmlWriter> body)
        {
            var sb = new StringBuilder();
            var settings = new XmlWriterSettings { Encoding = new UTF8Encoding(false), Indent = false, OmitXmlDeclaration = false };
            using (var sw = new Utf8StringWriter(sb))
            using (var w = XmlWriter.Create(sw, settings))
            {
                w.WriteStartDocument();
                w.WriteStartElement("S", "Envelope", req.SoapNamespace);
                w.WriteAttributeString("xmlns", "wsse", null, WSSE);
                w.WriteAttributeString("xmlns", "wsu", null, WSU);
                w.WriteAttributeString("xmlns", "wst", null, WST);
                w.WriteAttributeString("xmlns", "psf", null, PSF);
                w.WriteAttributeString("xmlns", "wsa", null, WSA);
                body(w);
                w.WriteEndElement();
                w.WriteEndDocument();
            }
            return sb.ToString();
        }

        static string Iso(DateTime t) => t.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

        sealed class Utf8StringWriter(StringBuilder sb) : StringWriter(sb, CultureInfo.InvariantCulture)
        {
            public override Encoding Encoding => Encoding.UTF8;
        }
    }
}
