using MongoDB.Bson.Serialization.Attributes;
using System;

namespace Zune.DB.Models
{
    /// <summary>
    /// A profile picture or background a member set from the Zune software: either the
    /// uploaded image bytes, or a catalog image the member picked (by resource id).
    /// </summary>
    public class ProfileImage
    {
        /// <summary>"{memberId}:usertile" or "{memberId}:background".</summary>
        [BsonId]
        public string Key { get; set; }

        public Guid MemberId { get; set; }
        public string Kind { get; set; }
        public string ContentType { get; set; }
        public byte[] Data { get; set; }
        public string ResourceId { get; set; }
        public DateTime Updated { get; set; }

        public static string MakeKey(Guid memberId, string kind) => $"{memberId}:{kind}";
    }
}
