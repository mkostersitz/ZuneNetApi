using MongoDB.Bson.Serialization.Attributes;
using System;

namespace Zune.DB.Models
{
    /// <summary>A comment left on a member's profile (comments.zune.net).</summary>
    public class ProfileComment
    {
        public const string ID_PREFIX = "urn:x-zune-membercomment:";

        [BsonId]
        public Guid Id { get; set; }

        /// <summary>The member whose profile the comment is on.</summary>
        public Guid ProfileId { get; set; }

        public Guid AuthorId { get; set; }
        public string AuthorTag { get; set; }

        public string Text { get; set; }
        public DateTime Posted { get; set; }
    }
}
