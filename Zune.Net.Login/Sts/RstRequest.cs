using System.Collections.Generic;
using System.IO;
using System.Xml;
using System.Xml.XPath;

namespace Zune.Net.Login.Sts
{
    /// <summary>One token the client asked for, e.g. http://Passport.NET/tb or zune.net.</summary>
    public record RequestedToken(string Id, string Address, string? Policy);

    /// <summary>
    /// The parts of an IDCRL (msidcrl40.dll) RST2.srf request that a local token
    /// service needs. Parsed by local name so SOAP 1.1 and 1.2 envelopes both work.
    /// </summary>
    public class RstRequest
    {
        public string SoapNamespace { get; private init; } = SoapNs12;
        public string? UserName { get; private init; }
        public string? Password { get; private init; }

        /// <summary>
        /// CipherValue of a Passport.NET/tb (DA) token the client presents instead of a
        /// password when it re-authenticates a saved session.
        /// </summary>
        public string? DaToken { get; private init; }

        public List<RequestedToken> Tokens { get; } = new();

        /// <summary>
        /// True when the body is a ps:RequestMultipleSecurityTokens (answered with a
        /// collection); false for a lone wst:RequestSecurityToken, which IDCRL sends when
        /// it refreshes one service ticket with its DA token and expects a single
        /// RequestSecurityTokenResponse back.
        /// </summary>
        public bool IsMultiple { get; private init; } = true;

        public const string SoapNs12 = "http://www.w3.org/2003/05/soap-envelope";
        public const string SoapNs11 = "http://schemas.xmlsoap.org/soap/envelope/";

        public static RstRequest Parse(string xml)
        {
            var nav = new XPathDocument(new StringReader(xml)).CreateNavigator();
            nav.MoveToFollowing(XPathNodeType.Element);
            string soapNs = nav.NamespaceURI is SoapNs11 ? SoapNs11 : SoapNs12;
            nav.MoveToRoot();

            var header = nav.SelectSingleNode("/*[local-name()='Envelope']/*[local-name()='Header']");
            var request = new RstRequest
            {
                SoapNamespace = soapNs,
                UserName = Text(header, ".//*[local-name()='UsernameToken']/*[local-name()='Username']"),
                Password = Text(header, ".//*[local-name()='UsernameToken']/*[local-name()='Password']"),
                DaToken = Text(header, ".//*[local-name()='EncryptedData']//*[local-name()='CipherValue']"),
                IsMultiple = nav.SelectSingleNode("/*[local-name()='Envelope']/*[local-name()='Body']/*[local-name()='RequestMultipleSecurityTokens']") != null
                    || nav.SelectSingleNode("/*[local-name()='Envelope']/*[local-name()='Body']/*[local-name()='RequestSecurityToken']") == null,
            };

            var rsts = nav.Select("/*[local-name()='Envelope']/*[local-name()='Body']//*[local-name()='RequestSecurityToken']");
            int index = 0;
            while (rsts.MoveNext())
            {
                var rst = rsts.Current!;
                string id = rst.GetAttribute("Id", string.Empty);
                if (string.IsNullOrEmpty(id))
                    id = "RST" + index;
                string? address = Text(rst, ".//*[local-name()='AppliesTo']//*[local-name()='Address']");
                string? policy = rst.SelectSingleNode(".//*[local-name()='PolicyReference']/@URI")?.Value;
                if (!string.IsNullOrWhiteSpace(address))
                    request.Tokens.Add(new RequestedToken(id, address.Trim(), policy?.Trim()));
                index++;
            }

            return request;
        }

        static string? Text(XPathNavigator? nav, string xpath)
        {
            string? value = nav?.SelectSingleNode(xpath)?.Value;
            return string.IsNullOrEmpty(value) ? null : value;
        }
    }
}
