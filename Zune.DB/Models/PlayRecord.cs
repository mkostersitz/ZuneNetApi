using MongoDB.Bson.Serialization.Attributes;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace Zune.DB.Models
{
    /// <summary>
    /// One action from a Zune usage report (stats.zune.net/v4.0/usage), most often a
    /// trackPlay. Fields keeps every child element the client sent, since the report's
    /// exact shape is still being learned; the named properties are filled from it.
    /// </summary>
    public class PlayRecord
    {
        [BsonId]
        public Guid Id { get; set; }
        public Guid MemberId { get; set; }
        public string ActionType { get; set; }
        public DateTime Played { get; set; }
        public DateTime Received { get; set; }

        public Guid MediaId { get; set; }
        public string Title { get; set; }
        public string Artist { get; set; }
        public Guid ArtistId { get; set; }
        public string Album { get; set; }
        public Guid AlbumId { get; set; }

        public Dictionary<string, string> Fields { get; set; } = new();

        /// <summary>
        /// Identifies the action across reports. The Zune software sends every action again in
        /// each usage report (about every 10 minutes) until it is cleared, so the same play
        /// arrives many times; only the first copy is stored.
        /// </summary>
        public string Key { get; set; }

        /// <summary>A hash of the member, the action type and every field the client sent.</summary>
        public static string MakeKey(Guid memberId, string actionType, IReadOnlyDictionary<string, string> fields)
        {
            var sb = new StringBuilder();
            sb.Append(memberId.ToString("N")).Append('\n').Append(actionType).Append('\n');
            foreach (var kv in (fields ?? new Dictionary<string, string>()).OrderBy(kv => kv.Key, StringComparer.Ordinal))
                sb.Append(kv.Key).Append('=').Append(kv.Value).Append('\n');
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()))).ToLowerInvariant();
        }
    }
}
