using System;

namespace Zune.DB.Models
{
    /// <summary>
    /// A song bought in the Zune software with Microsoft Points. Buying an album records
    /// one of these for each of its songs, sharing the album's transaction id. The purchase
    /// is simulated: the points come off the member's balance, nothing else is charged.
    /// </summary>
    public class MediaPurchase
    {
        public string TransactionId { get; set; }
        public string OfferId { get; set; }

        /// <summary>MusicBrainz recording id of the song.</summary>
        public Guid TrackId { get; set; }
        public string Title { get; set; }
        public int TrackNumber { get; set; }
        public TimeSpan Length { get; set; }

        public Guid ArtistId { get; set; }
        public string ArtistName { get; set; }

        /// <summary>MusicBrainz release id, when known.</summary>
        public Guid AlbumId { get; set; }
        public string AlbumTitle { get; set; }

        /// <summary>Points charged for this song (for an album, its share of the price).</summary>
        public int Points { get; set; }
        public bool BoughtAsAlbum { get; set; }

        /// <summary>"onedrive" when the member already had the song in their linked OneDrive (0 points).</summary>
        public string Source { get; set; }
        public DateTime PurchaseDate { get; set; }
    }
}
