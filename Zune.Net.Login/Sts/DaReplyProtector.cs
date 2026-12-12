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
    /// P_SHA1); the block cipher isn't named there, so it is configurable.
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

        public enum Cipher { Aes256, Aes128, TripleDes }

        public static Cipher ParseCipher(string? name) => (name ?? string.Empty).ToLowerInvariant() switch
        {
            "aes128" => Cipher.Aes128,
            "tripledes" or "3des" => Cipher.TripleDes,
            _ => Cipher.Aes256,
        };

        public static string Protect(string plainEnvelope, byte[] sessionKey, Cipher cipher)
        {
            var plain = new XmlDocument { PreserveWhitespace = true };
            plain.LoadXml(plainEnvelope);
            var ns = new XmlNamespaceManager(plain.NameTable);
            ns.AddNamespace("S", plain.DocumentElement!.NamespaceURI);
            ns.AddNamespace("psf", PSF);
            ns.AddNamespace("wsu", WSU);

            var pp = plain.SelectSingleNode("/S:Envelope/S:Header/psf:pp", ns) as XmlElement
                ?? throw new InvalidOperationException("Reply has no psf:pp");
            var bodyContent = plain.SelectSingleNode("/S:Envelope/S:Body/*", ns) as XmlElement
                ?? throw new InvalidOperationException("Reply has no body");
            string soapNs = plain.DocumentElement.NamespaceURI;

            int keyLength = cipher switch { Cipher.Aes128 => 16, Cipher.TripleDes => 24, _ => 32 };
            byte[] encNonce = RandomNumberGenerator.GetBytes(16);
            byte[] signNonce = RandomNumberGenerator.GetBytes(16);
            byte[] encKey = PSha1(sessionKey, Concat(Encoding.ASCII.GetBytes(DK_LABEL), encNonce), keyLength);
            byte[] signKey = PSha1(sessionKey, Concat(Encoding.ASCII.GetBytes(DK_LABEL), signNonce), 32);

            var doc = new XmlDocument { PreserveWhitespace = true };
            doc.AppendChild(doc.CreateXmlDeclaration("1.0", "utf-8", null));
            var env = doc.CreateElement("S", "Envelope", soapNs);
            doc.AppendChild(env);
            foreach (var (prefix, uri) in new[] { ("wsse", WSSE), ("wsu", WSU), ("wssc", WSSC), ("psf", PSF), ("xenc", XENC), ("ds", DS),
                ("wst", "http://schemas.xmlsoap.org/ws/2005/02/trust"), ("wsa", "http://www.w3.org/2005/08/addressing") })
                env.SetAttribute("xmlns:" + prefix, uri);

            var header = doc.CreateElement("S", "Header", soapNs);
            env.AppendChild(header);

            // Keep the addressing headers from the plain reply.
            foreach (XmlNode node in plain.SelectNodes("/S:Envelope/S:Header/*[local-name()='Action' or local-name()='To']", ns)!)
                header.AppendChild(doc.ImportNode(node, true));

            var encryptedPP = doc.CreateElement("psf", "EncryptedPP", PSF);
            encryptedPP.AppendChild(EncryptedData(doc, "BinaryDAToken1", Standalone(pp), encKey, cipher));
            header.AppendChild(encryptedPP);

            var security = doc.CreateElement("wsse", "Security", WSSE);
            security.SetAttribute("mustUnderstand", soapNs, "1");
            header.AppendChild(security);
            security.AppendChild(DerivedKey(doc, "EncKey", encNonce, keyLength));
            security.AppendChild(DerivedKey(doc, "SignKey", signNonce, 32));

            DateTime now = DateTime.UtcNow;
            var ts = doc.CreateElement("wsu", "Timestamp", WSU);
            ts.SetAttribute("Id", WSU, "Timestamp");
            AppendText(doc, ts, "wsu", "Created", WSU, now.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'"));
            AppendText(doc, ts, "wsu", "Expires", WSU, now.AddMinutes(5).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'"));
            security.AppendChild(ts);

            var body = doc.CreateElement("S", "Body", soapNs);
            body.AppendChild(EncryptedData(doc, "BinaryDAToken0", Standalone(bodyContent), encKey, cipher));
            env.AppendChild(body);

            // Sign the timestamp and both encrypted parts with SignKey.
            var signed = new WsuSignedXml(doc);
            signed.SignedInfo.CanonicalizationMethod = SignedXml.XmlDsigExcC14NTransformUrl;
            foreach (string id in new[] { "Timestamp", "BinaryDAToken1", "BinaryDAToken0" })
            {
                var reference = new Reference("#" + id) { DigestMethod = SignedXml.XmlDsigSHA1Url };
                reference.AddTransform(new XmlDsigExcC14NTransform());
                signed.AddReference(reference);
            }
            var keyInfo = new KeyInfo();
            keyInfo.AddClause(new KeyInfoNode(StrReference(doc, "#SignKey")));
            signed.KeyInfo = keyInfo;
            using (var hmac = new HMACSHA1(signKey))
                signed.ComputeSignature(hmac);
            security.AppendChild(doc.ImportNode(signed.GetXml(), true));

            using var sw = new Utf8StringWriter();
            using (var xw = XmlWriter.Create(sw, new XmlWriterSettings { Encoding = new UTF8Encoding(false) }))
                doc.Save(xw);
            return sw.ToString();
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

        static XmlElement EncryptedData(XmlDocument doc, string id, string plaintext, byte[] key, Cipher cipher)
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
                algorithm = XENC + (cipher == Cipher.Aes128 ? "aes128-cbc" : "aes256-cbc");
            }

            var ed = doc.CreateElement("xenc", "EncryptedData", XENC);
            ed.SetAttribute("Id", id);
            ed.SetAttribute("Type", XENC + "Element");
            var method = doc.CreateElement("xenc", "EncryptionMethod", XENC);
            method.SetAttribute("Algorithm", algorithm);
            ed.AppendChild(method);
            var keyInfo = doc.CreateElement("ds", "KeyInfo", DS);
            keyInfo.AppendChild(StrReference(doc, "#EncKey"));
            ed.AppendChild(keyInfo);
            var cipherData = doc.CreateElement("xenc", "CipherData", XENC);
            AppendText(doc, cipherData, "xenc", "CipherValue", XENC, Convert.ToBase64String(ivAndCipher));
            ed.AppendChild(cipherData);
            return ed;
        }

        static XmlElement DerivedKey(XmlDocument doc, string id, byte[] nonce, int length)
        {
            var dkt = doc.CreateElement("wssc", "DerivedKeyToken", WSSC);
            dkt.SetAttribute("Id", WSU, id);
            dkt.SetAttribute("Algorithm", "http://schemas.xmlsoap.org/ws/2005/02/sc/dk/p_sha1");
            var rtr = doc.CreateElement("wsse", "RequestedTokenReference", WSSE);
            var kid = doc.CreateElement("wsse", "KeyIdentifier", WSSE);
            kid.SetAttribute("ValueType", SAML_ASSERTION_ID);
            rtr.AppendChild(kid);
            var reference = doc.CreateElement("wsse", "Reference", WSSE);
            reference.SetAttribute("URI", string.Empty);
            rtr.AppendChild(reference);
            dkt.AppendChild(rtr);
            AppendText(doc, dkt, "wssc", "Length", WSSC, length.ToString());
            AppendText(doc, dkt, "wssc", "Nonce", WSSC, Convert.ToBase64String(nonce));
            return dkt;
        }

        static XmlElement StrReference(XmlDocument doc, string uri)
        {
            var str = doc.CreateElement("wsse", "SecurityTokenReference", WSSE);
            var reference = doc.CreateElement("wsse", "Reference", WSSE);
            reference.SetAttribute("URI", uri);
            str.AppendChild(reference);
            return str;
        }

        static void AppendText(XmlDocument doc, XmlElement parent, string prefix, string name, string ns, string text)
        {
            var e = doc.CreateElement(prefix, name, ns);
            e.InnerText = text;
            parent.AppendChild(e);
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

        /// <summary>Lets references find elements by wsu:Id as well as Id.</summary>
        sealed class WsuSignedXml(XmlDocument doc) : SignedXml(doc)
        {
            public override XmlElement? GetIdElement(XmlDocument? document, string idValue)
            {
                var found = base.GetIdElement(document, idValue);
                if (found != null || document == null)
                    return found;
                var ns = new XmlNamespaceManager(document.NameTable);
                ns.AddNamespace("wsu", WSU);
                return document.SelectSingleNode($"//*[@wsu:Id='{idValue}']", ns) as XmlElement;
            }
        }

        sealed class Utf8StringWriter : StringWriter
        {
            public override Encoding Encoding => Encoding.UTF8;
        }
    }
}
