using Atom;
using System.Collections.Generic;
using System.Xml.Serialization;

namespace Zune.Xml.Commerce
{
    /// <summary>
    /// Answer to billing/enumeratesubscriptionoffers. Zune Pass can't be bought any more,
    /// so no offers are listed.
    /// </summary>
    [XmlRoot(nameof(EnumerateSubscriptionsResponse), Namespace = Constants.ZUNE_COMMERCE_NAMESPACE)]
    public class EnumerateSubscriptionsResponse
    {
        [XmlArrayItem("SubscriptionOffer")]
        public List<object> SubscriptionOffers { get; set; } = new();
    }
}
