using MongoDB.Bson.Serialization.Attributes;
using System;

namespace Zune.DB.Models
{
    /// <summary>
    /// A song on a member's Favorites list (BuiltIn-FavoriteTracks). Zune adds one when the
    /// member picks "Add to favorites" (a POST to the playlist) or rates the song with the
    /// heart (a trackRate action in a usage report).
    /// </summary>
    public class FavoriteTrack
    {
        /// <summary>"{memberId}:{mediaId}", so a song is on the list at most once.</summary>
        [BsonId]
        public string Key { get; set; }
        public Guid MemberId { get; set; }
        public Guid MediaId { get; set; }
        public DateTime Added { get; set; }
        /// <summary>"favorites" (Add to favorites) or "rating" (the heart).</summary>
        public string Source { get; set; }

        public string Title { get; set; }
        public string Artist { get; set; }
        public Guid ArtistId { get; set; }
        public string Album { get; set; }
        public Guid AlbumId { get; set; }

        public static string MakeKey(Guid memberId, Guid mediaId) => $"{memberId}:{mediaId}";
    }
}
