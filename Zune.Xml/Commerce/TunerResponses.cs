using Atom;
using System.Collections.Generic;
using System.Xml.Serialization;

namespace Zune.Xml.Commerce
{
    /// <summary>
    /// Answer to tuner/getregistrationinfo, the list of PCs and devices registered to
    /// the account for Zune Pass. The Zune software reads
    /// GetTunerRegistrationInfoResponse/RegisteredTuners/MediaTypeTunerPair.
    /// </summary>
    [XmlRoot(nameof(GetTunerRegistrationInfoResponse), Namespace = Constants.ZUNE_COMMERCE_NAMESPACE)]
    public class GetTunerRegistrationInfoResponse
    {
        [XmlArrayItem("MediaTypeTunerPair")]
        public List<object> RegisteredTuners { get; set; } = new();
    }

    [XmlRoot(nameof(RegisterTunerResponse), Namespace = Constants.ZUNE_COMMERCE_NAMESPACE)]
    public class RegisterTunerResponse
    {
    }

    [XmlRoot(nameof(DeregisterTunerResponse), Namespace = Constants.ZUNE_COMMERCE_NAMESPACE)]
    public class DeregisterTunerResponse
    {
    }
}
