using System;
using System.IO;
using System.Security.Cryptography;
using System.Security.Cryptography.Xml;
using System.Text;
using System.Xml;

namespace Zune.Net.Login.Sts
{
    /// <summary>
    /// Wraps an RST2 reply the way login.live.com answered requests that IDCRL signs
    /// with its DA session key (msidcrl40 5.x refuses a plain reply to those):
    /// <list type="bullet">
    /// <item>two wssc:DerivedKeyTokens, EncKey and SignKey, each derived from the DA
    /// session key (the BinarySecret we issued with the DA token) with P_SHA1, the
    /// label "WS-SecureConversationWS-SecureConversation" and a fresh nonce;</item>
    /// <item>psf:pp moved into psf:EncryptedPP and the body replaced by
    /// xenc:EncryptedData, both encrypted with EncKey;</item>
    /// <item>an HMAC-SHA1 ds:Signature (exclusive c14n, SHA-1 digests) with SignKey
    /// over the timestamp and both encrypted parts.</item>
    /// </list>
    /// The algorithms are the ones msidcrl40.dll names (hmac-sha1, sha1, exc-c14n,
    /// P_SHA1, 24-byte keys); the block cipher is not named there, so it is configurable.
    /// </summary>
    public static class DaReplyProtector
    {
        const string S12 = "http://www.w3.org/2003/05/soap-envelope";
        const string PSF = "http://schemas.microsoft.com/Passport/SoapServices/SOAPFault";
        const string WSSE = "http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-wssecurity-secext-1.0.xsd";
        const string WSU = "http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-wssecurity-utility-1.0.xsd";
        const string WSSC = "http://schemas.xmlsoap.org/ws/2005/02/sc";
        const string XENC = "http://www.w3.org/2001/04/xmlenc#";
        const string DS = "http://www.w3.org/2000/09/xmldsig#";
        const string SAML_ASSERTION_ID = "http://docs.oasis-open.org/wss/2004/XX/oasis-2004XX-wss-saml-token-profile-1.0#SAMLAssertionID";
        const string DK_LABEL = "WS-SecureConversationWS-SecureConversation";

        public enum Cipher { TripleDes, Aes192, Aes256 }

        public static Cipher ParseCipher(string? name) => (name ?? string.Empty).ToLowerInvariant() switch
        {
            "aes192" => Cipher.Aes192,
            "aes256" => Cipher.Aes256,
            _ => Cipher.TripleDes,
        };

        /// <summary>
        /// msidcrl40 derives 24-byte keys (P_SHA1, doubled label): its own request
        /// signatures only verify that way. 24 bytes is a 3DES key, which is also the
        /// cipher of the DA token itself.
        /// </summary>
        public const int DerivedKeyLength = 24;

        public static string Protect(string plainEnvelope, byte[] sessionKey, Cipher cipher)
        {
            var plain = new XmlDocument { PreserveWhitespace = true };
            plain.LoadXml(plainEnvelope);
            var ns = new XmlNamespaceManager(plain.NameTable);
            ns.AddNamespace("S", plain.DocumentElement!.NamespaceURI);
            ns.AddNamespace("psf", PSF);

            var pp = plain.SelectSingleNode("/S:Envelope/S:Header/psf:pp", ns) as XmlElement
                ?? throw new InvalidOperationException("Reply has no psf:pp");
            var bodyContent = plain.SelectSingleNode("/S:Envelope/S:Body/*", ns) as XmlElement
                ?? throw new InvalidOperationException("Reply has no body");
            string soapNs = plain.DocumentElement.NamespaceURI;
            var addressing = new StringBuilder();
            foreach (XmlNode node in plain.SelectNodes("/S:Envelope/S:Header/*[local-name()='Action' or local-name()='To']", ns)!)
                addressing.Append(node.OuterXml);

            int keyLength = cipher == Cipher.Aes256 ? 32 : DerivedKeyLength;
            byte[] label = Encoding.ASCII.GetBytes(DK_LABEL);
            byte[] encNonce = RandomNumberGenerator.GetBytes(24);
            byte[] signNonce = RandomNumberGenerator.GetBytes(24);
            byte[] encKey = PSha1(sessionKey, Concat(label, encNonce), keyLength);
            byte[] signKey = PSha1(sessionKey, Concat(label, signNonce), DerivedKeyLength);

            // Every signed element is written in its exclusive-c14n form (namespaces
            // declared where first used, attributes in order, no empty-element tags),
            // so its digest is the same whether the verifier canonicalizes the element
            // or hashes it as written; msidcrl itself hashes its own request elements
            // as written.
            string now = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'");
            string expires = DateTime.UtcNow.AddMinutes(5).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'");
            string timestamp = $"<wsu:Timestamp xmlns:wsu=\"{WSU}\" wsu:Id=\"Timestamp\"><wsu:Created>{now}</wsu:Created><wsu:Expires>{expires}</wsu:Expires></wsu:Timestamp>";
            string encPP = EncryptedData("BinaryDAToken1", Standalone(pp), encKey, cipher);
            // msidcrl (VSig_Decrypt_GetRSTR) takes the wsu:Id of the Timestamp, of the
            // EncryptedPP's EncryptedData and of S:Body, and needs a signed Reference to
            // each; without the Body one it fails "Reference RSTR is missing" (0x80048109).
            // The body's EncryptedData inherits wsu from S:Body, so the Body text below is
            // its own exclusive-c14n form.
            string encBody = EncryptedData("BinaryDAToken0", Standalone(bodyContent), encKey, cipher, declareWsu: false);
            string body = $"<S:Body xmlns:S=\"{soapNs}\" xmlns:wsu=\"{WSU}\" wsu:Id=\"RSTR\">{encBody}</S:Body>";

            var signedInfo = new StringBuilder();
            signedInfo.Append($"<SignedInfo xmlns=\"{DS}\"><CanonicalizationMethod Algorithm=\"http://www.w3.org/2001/10/xml-exc-c14n#\"></CanonicalizationMethod><SignatureMethod Algorithm=\"http://www.w3.org/2000/09/xmldsig#hmac-sha1\"></SignatureMethod>");
            foreach (var (id, xml) in new[] { ("Timestamp", timestamp), ("BinaryDAToken1", encPP), ("RSTR", body) })
            {
                string digest = Convert.ToBase64String(SHA1.HashData(Encoding.UTF8.GetBytes(xml)));
                signedInfo.Append($"<Reference URI=\"#{id}\"><Transforms><Transform Algorithm=\"http://www.w3.org/2001/10/xml-exc-c14n#\"></Transform></Transforms><DigestMethod Algorithm=\"http://www.w3.org/2000/09/xmldsig#sha1\"></DigestMethod><DigestValue>{digest}</DigestValue></Reference>");
            }
            signedInfo.Append("</SignedInfo>");
            string signatureValue;
            using (var hmac = new HMACSHA1(signKey))
                signatureValue = Convert.ToBase64String(hmac.ComputeHash(Encoding.UTF8.GetBytes(signedInfo.ToString())));

            string Dkt(string id, byte[] nonce) =>
                $"<wssc:DerivedKeyToken wsu:Id=\"{id}\"><wsse:RequestedTokenReference><wsse:KeyIdentifier ValueType=\"{SAML_ASSERTION_ID}\"></wsse:KeyIdentifier><wsse:Reference URI=\"\"></wsse:Reference></wsse:RequestedTokenReference><wssc:Nonce>{Convert.ToBase64String(nonce)}</wssc:Nonce></wssc:DerivedKeyToken>";

            var sb = new StringBuilder();
            sb.Append("<?xml version=\"1.0\" encoding=\"utf-8\"?>");
            sb.Append($"<S:Envelope xmlns:S=\"{soapNs}\" xmlns:wsse=\"{WSSE}\" xmlns:wsu=\"{WSU}\" xmlns:wssc=\"{WSSC}\" xmlns:psf=\"{PSF}\" xmlns:wst=\"http://schemas.xmlsoap.org/ws/2005/02/trust\" xmlns:wsa=\"http://www.w3.org/2005/08/addressing\">");
            sb.Append("<S:Header>");
            sb.Append(addressing);
            sb.Append("<psf:EncryptedPP>").Append(encPP).Append("</psf:EncryptedPP>");
            sb.Append($"<wsse:Security S:mustUnderstand=\"1\">");
            sb.Append(Dkt("EncKey", encNonce)).Append(Dkt("SignKey", signNonce));
            sb.Append(timestamp);
            sb.Append($"<Signature xmlns=\"{DS}\">").Append(signedInfo)
              .Append($"<SignatureValue>{signatureValue}</SignatureValue><KeyInfo><wsse:SecurityTokenReference><wsse:Reference URI=\"#SignKey\"></wsse:Reference></wsse:SecurityTokenReference></KeyInfo></Signature>");
            sb.Append("</wsse:Security></S:Header>");
            sb.Append(body).Append("</S:Envelope>");
            return sb.ToString();
        }

        /// <summary>P_SHA1 from RFC 2246 / WS-SecureConversation.</summary>
        public static byte[] PSha1(byte[] secret, byte[] seed, int length)
        {
            using var hmac = new HMACSHA1(secret);
            var output = new byte[length];
            byte[] a = seed;
            int offset = 0;
            while (offset < length)
            {
                a = hmac.ComputeHash(a);
                byte[] block = hmac.ComputeHash(Concat(a, seed));
                int n = Math.Min(block.Length, length - offset);
                Buffer.BlockCopy(block, 0, output, offset, n);
                offset += n;
            }
            return output;
        }

        static string EncryptedData(string id, string plaintext, byte[] key, Cipher cipher, bool declareWsu = true)
        {
            byte[] data = Encoding.UTF8.GetBytes(plaintext);
            byte[] ivAndCipher;
            string algorithm;
            if (cipher == Cipher.TripleDes)
            {
                using var des = TripleDES.Create();
                des.Key = key;
                des.GenerateIV();
                ivAndCipher = Concat(des.IV, des.EncryptCbc(data, des.IV, PaddingMode.PKCS7));
                algorithm = XENC + "tripledes-cbc";
            }
            else
            {
                using var aes = Aes.Create();
                aes.Key = key;
                aes.GenerateIV();
                ivAndCipher = Concat(aes.IV, aes.EncryptCbc(data, aes.IV, PaddingMode.PKCS7));
                algorithm = XENC + (cipher == Cipher.Aes192 ? "aes192-cbc" : "aes256-cbc");
            }

            // Same shape as the DA token: xmlenc as the default namespace. msidcrl finds
            // signed parts by wsu:Id ("no attribute - wsu:Id ... Reference RSTR is missing",
            // 0x80048109), so carry both. Written in exc-c14n order (namespace declarations,
            // then unqualified attributes, then wsu:Id), as the digest is taken over this text.
            string wsuDecl = declareWsu ? $" xmlns:wsu=\"{WSU}\"" : "";
            return $"<EncryptedData xmlns=\"{XENC}\"{wsuDecl} Id=\"{id}\" Type=\"{XENC}Element\" wsu:Id=\"{id}\"><EncryptionMethod Algorithm=\"{algorithm}\"></EncryptionMethod>"
                + $"<ds:KeyInfo xmlns:ds=\"{DS}\"><wsse:SecurityTokenReference xmlns:wsse=\"{WSSE}\"><wsse:Reference URI=\"#EncKey\"></wsse:Reference></wsse:SecurityTokenReference></ds:KeyInfo>"
                + $"<CipherData><CipherValue>{Convert.ToBase64String(ivAndCipher)}</CipherValue></CipherData></EncryptedData>";
        }

        /// <summary>
        /// Serializes an element on its own, declaring every namespace it uses, so it
        /// parses after decryption without the envelope around it.
        /// </summary>
        static string Standalone(XmlElement element)
        {
            var copy = new XmlDocument { PreserveWhitespace = true };
            copy.AppendChild(copy.ImportNode(element, true));
            using var sw = new StringWriter();
            using (var xw = XmlWriter.Create(sw, new XmlWriterSettings { OmitXmlDeclaration = true, NamespaceHandling = NamespaceHandling.OmitDuplicates }))
                copy.DocumentElement!.WriteTo(xw);
            return sw.ToString();
        }

        static byte[] Concat(byte[] a, byte[] b)
        {
            var r = new byte[a.Length + b.Length];
            Buffer.BlockCopy(a, 0, r, 0, a.Length);
            Buffer.BlockCopy(b, 0, r, a.Length, b.Length);
            return r;
        }

        sealed class Utf8StringWriter : StringWriter
        {
            public override Encoding Encoding => Encoding.UTF8;
        }
    }
}
