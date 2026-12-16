using Atom;
using Atom.Xml;
using System.Xml.Serialization;

namespace Zune.Xml.SocialApi
{
    /// <summary>A comment on a member's profile, as an Atom entry in comments.zune.net feeds.</summary>
    [XmlRoot("entry", Namespace = Constants.ATOM_NAMESPACE)]
    public class Comment : Entry
    {
        [XmlElement(ElementName = "author")]
        public Author Author { get; set; }
    }
}
