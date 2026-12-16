using MongoDB.Bson.Serialization.Attributes;
using System;

namespace Zune.DB.Models
{
    /// <summary>
    /// A message in a member's Zune inbox: a text message, a friend request, or something
    /// shared from the Zune software (song, album, playlist, video, podcast, profile card).
    /// One document per recipient, so each recipient can read and delete their own copy.
    /// </summary>
    public class InboxMessage
    {
        [BsonId]
        public Guid Id { get; set; }

        public Guid RecipientId { get; set; }
        public string RecipientTag { get; set; }

        public Guid SenderId { get; set; }
        public string SenderTag { get; set; }

        /// <summary>The client's message type: message, friendrequest, song, album, playlist, video, movie, movietrailer, podcast, card.</summary>
        public string Type { get; set; }
        public string Subject { get; set; }
        public string Text { get; set; }
        public DateTime Received { get; set; }
        public bool IsRead { get; set; }

        public Guid MediaId { get; set; }
        public bool Wishlist { get; set; }

        // Attachment details, as the client sent them.
        public string ZuneTag { get; set; }
        public string PodcastName { get; set; }
        public string PodcastUrl { get; set; }
        public Guid PodcastMediaId { get; set; }
        public string PlaylistName { get; set; }
    }
}
