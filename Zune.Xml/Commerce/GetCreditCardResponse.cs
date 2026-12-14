using Atom;
using System.Collections.Generic;
using System.Xml.Serialization;

namespace Zune.Xml.Commerce
{
    /// <summary>
    /// Answer to billing/getcreditcards. The Zune software reads
    /// GetCreditCardResponse/CreditCards/ZuneCreditCard; this server stores no payment
    /// details, so the list is always empty.
    /// </summary>
    [XmlRoot(nameof(GetCreditCardResponse), Namespace = Constants.ZUNE_COMMERCE_NAMESPACE)]
    public class GetCreditCardResponse
    {
        [XmlArrayItem("ZuneCreditCard")]
        public List<object> CreditCards { get; set; } = new();
    }
}
