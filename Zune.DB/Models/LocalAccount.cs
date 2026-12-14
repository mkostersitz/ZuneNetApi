using MongoDB.Bson.Serialization.Attributes;

namespace Zune.DB.Models
{
    /// <summary>
    /// A sign-in account owned by this server. Replaces the Windows Live ID account
    /// that the Zune software used to sign in with, now that login.live.com no
    /// longer accepts the legacy RST protocol.
    /// </summary>
    public class LocalAccount
    {
        /// <summary>The sign-in name (normalized: trimmed, lower case).</summary>
        [BsonId]
        public string UserName { get; set; } = null!;

        /// <summary>PBKDF2-SHA256 hash of the password, hex encoded.</summary>
        public string PasswordHash { get; set; } = null!;

        /// <summary>Random salt for <see cref="PasswordHash"/>, hex encoded.</summary>
        public string PasswordSalt { get; set; } = null!;

        public int PasswordIterations { get; set; }

        /// <summary>16 hex digit Passport CID reported to the client.</summary>
        public string Cid { get; set; } = null!;

        /// <summary>16 hex digit Passport PUID reported to the client.</summary>
        public string Puid { get; set; } = null!;
    }
}
