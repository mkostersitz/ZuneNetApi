using MongoDB.Bson.Serialization.Attributes;
using System;
using System.Collections.Generic;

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
    }
}
