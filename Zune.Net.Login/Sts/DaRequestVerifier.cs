using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.Xml;
using System.Text;
using System.Xml;

namespace Zune.Net.Login.Sts
{
    /// <summary>
    /// Diagnostic: checks the signature IDCRL put on a DA-signed RST2 request against
    /// several key-derivation variants. The variant that matches is how msidcrl derives
    /// keys from the DA session key, so our encrypted reply has to use the same one.
    /// </summary>
    public static class DaRequestVerifier
    {
        const string WSU = "http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-wssecurity-utility-1.0.xsd";
        const string WSSC = "http://schemas.xmlsoap.org/ws/2005/02/sc";
        const string DS = "http://www.w3.org/2000/09/xmldsig#";

        public static IEnumerable<string> Diagnose(string requestXml, byte[] sessionKey)
        {
            var doc = new XmlDocument { PreserveWhitespace = true };
            doc.LoadXml(requestXml);
            var ns = new XmlNamespaceManager(doc.NameTable);
            ns.AddNamespace("ds", DS);
            ns.AddNamespace("wssc", WSSC);
            ns.AddNamespace("wsu", WSU);

            var signedInfo = doc.SelectSingleNode("//ds:Signature/ds:SignedInfo", ns) as XmlElement;
            string? sigValue = doc.SelectSingleNode("//ds:Signature/ds:SignatureValue", ns)?.InnerText.Trim();
            string? sigMethod = signedInfo?.SelectSingleNode("ds:SignatureMethod/@Algorithm", ns)?.Value;
            if (signedInfo == null || sigValue == null)
            {
                yield return "no ds:Signature in request";
                yield break;
            }
            yield return $"signature method {sigMethod}, session key {sessionKey.Length} bytes";

            // Which derived key signed it?
            string keyRef = (doc.SelectSingleNode("//ds:Signature/ds:KeyInfo//*[local-name()='Reference']/@URI", ns)?.Value ?? "#SignKey").TrimStart('#');
            var dkt = doc.SelectSingleNode($"//wssc:DerivedKeyToken[@wsu:Id='{keyRef}']", ns) as XmlElement;
            string? nonceText = dkt?.SelectSingleNode("wssc:Nonce", ns)?.InnerText.Trim();
            string? lengthText = dkt?.SelectSingleNode("wssc:Length", ns)?.InnerText.Trim();
            yield return $"signing key '{keyRef}': nonce {(nonceText == null ? "missing" : nonceText.Length + " chars")}, Length {(lengthText ?? "absent")}, DerivedKeyToken XML: {dkt?.OuterXml}";
            if (nonceText == null)
                yield break;
            byte[] nonce = Convert.FromBase64String(nonceText);

            // Reference digests tell us whether our canonicalization matches theirs.
            foreach (XmlElement reference in signedInfo.SelectNodes("ds:Reference", ns)!)
            {
                string id = reference.GetAttribute("URI").TrimStart('#');
                var target = doc.SelectSingleNode($"//*[@Id='{id}' or @wsu:Id='{id}']", ns);
                string expected = reference.SelectSingleNode("ds:DigestValue", ns)?.InnerText.Trim() ?? "";
                string transforms = string.Join(",", reference.SelectNodes("ds:Transforms/ds:Transform/@Algorithm", ns)!.Cast<XmlNode>().Select(n => n.Value!.Split('#').Last()));
                if (target == null)
                {
                    yield return $"reference #{id}: element not found";
                    continue;
                }
                string exc = Convert.ToBase64String(SHA1.HashData(Canon(target, exclusive: true)));
                string inc = Convert.ToBase64String(SHA1.HashData(Canon(target, exclusive: false)));
                yield return $"reference #{id} ({transforms}): exc-c14n {(exc == expected ? "MATCH" : "no")}, c14n {(inc == expected ? "MATCH" : "no")}";
            }

            byte[] siExc = Canon(signedInfo, exclusive: true);
            byte[] siInc = Canon(signedInfo, exclusive: false);
            byte[] expectedSig = Convert.FromBase64String(sigValue);
            bool any = false;

            foreach (string label in new[] { "WS-SecureConversationWS-SecureConversation", "WS-SecureConversation" })
            foreach (int len in new[] { 16, 20, 24, 32 })
            foreach (bool exclusive in new[] { true, false })
            {
                foreach (var (name, key) in new[]
                {
                    ("P_SHA1", DaReplyProtector.PSha1(sessionKey, Concat(Encoding.ASCII.GetBytes(label), nonce), len)),
                    ("SP800-108-HMAC-SHA256", Sp800108(sessionKey, Encoding.ASCII.GetBytes(label), nonce, len)),
                })
                {
                    byte[] mac = new HMACSHA1(key).ComputeHash(exclusive ? siExc : siInc);
                    if (expectedSig.Length <= mac.Length && mac.AsSpan(0, expectedSig.Length).SequenceEqual(expectedSig))
                    {
                        any = true;
                        yield return $"SIGNATURE MATCH: {name}, label '{label}', key length {len}, {(exclusive ? "exc-c14n" : "c14n")}";
                    }
                }
            }

            // Raw session key (no derivation) as a last resort.
            foreach (bool exclusive in new[] { true, false })
            {
                byte[] mac = new HMACSHA1(sessionKey).ComputeHash(exclusive ? siExc : siInc);
                if (mac.AsSpan(0, Math.Min(mac.Length, expectedSig.Length)).SequenceEqual(expectedSig))
                {
                    any = true;
                    yield return $"SIGNATURE MATCH: raw session key, {(exclusive ? "exc-c14n" : "c14n")}";
                }
            }

            if (!any)
                yield return $"no variant matched; SignedInfo (exc-c14n) = {Encoding.UTF8.GetString(siExc)}";
        }

        static byte[] Sp800108(byte[] key, byte[] label, byte[] context, int length)
        {
            using var hmac = new HMACSHA256(key);
            var output = new List<byte>();
            for (uint i = 1; output.Count < length; i++)
            {
                var input = new List<byte>();
                input.AddRange(BitConverter.GetBytes(i).Reverse());
                input.AddRange(label);
                input.Add(0);
                input.AddRange(context);
                input.AddRange(BitConverter.GetBytes((uint)length * 8).Reverse());
                output.AddRange(hmac.ComputeHash(input.ToArray()));
            }
            return output.Take(length).ToArray();
        }

        static byte[] Canon(XmlNode node, bool exclusive)
        {
            // Canonicalize the node in place in its document (namespace context kept).
            var nodes = node.SelectNodes("(descendant-or-self::node() | descendant-or-self::node()/@* | descendant-or-self::node()/namespace::*)")!;
            Transform t = exclusive ? new XmlDsigExcC14NTransform() : new XmlDsigC14NTransform();
            t.LoadInput(nodes);
            using var s = (Stream)t.GetOutput(typeof(Stream));
            using var ms = new MemoryStream();
            s.CopyTo(ms);
            return ms.ToArray();
        }

        static byte[] Concat(byte[] a, byte[] b)
        {
            var r = new byte[a.Length + b.Length];
            Buffer.BlockCopy(a, 0, r, 0, a.Length);
            Buffer.BlockCopy(b, 0, r, a.Length, b.Length);
            return r;
        }
    }
}
