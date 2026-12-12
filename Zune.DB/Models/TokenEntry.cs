using MongoDB.Bson.Serialization.Attributes;

namespace Zune.DB.Models
{
    public class TokenEntry
    {
        public TokenEntry()
        {

        }

        public TokenEntry(string tokenHash, string userName)
        {
            TokenHash = tokenHash;
            UserName = userName;
        }

        [BsonId]
        public string TokenHash { get; set; }
        
        public string UserName { get; set; }

        /// <summary>
        /// For DA tokens issued by the local token service: the base64 session key
        /// (proof token) the client signs later requests with. Null otherwise.
        /// </summary>
        [BsonIgnoreIfNull]
        public string SessionKey { get; set; }
    }
}
