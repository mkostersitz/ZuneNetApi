using System;

namespace Zune.Xml.Catalog
{
    /// <summary>
    /// What an offer or media instance id in a catalog right stands for.
    /// </summary>
    public enum MediaOfferKind
    {
        Unknown = 0,
        TrackPurchase = 1,
        AlbumPurchase = 2,
        TrackInstance = 3,
        AlbumInstance = 4,
        TrackPreview = 5,
        /// <summary>A Zune HD app's (free) Purchase offer; the media id is the catalog app id.</summary>
        AppPurchase = 6,
        /// <summary>A Zune HD app's media instance, what asset/location is asked to download.</summary>
        AppInstance = 7,
    }

    /// <summary>
    /// Offer ids and media instance ids for the catalog's purchase rights.
    ///
    /// The Zune software buys a song by sending back the offer id it found in the song's
    /// catalog rights (billing/purchaseasset), so the commerce service has to know which
    /// song an offer id belongs to without a shared table. The ids are therefore made from
    /// the MusicBrainz id itself: its bytes are mixed with a fixed salt and the GUID version
    /// nibble is replaced by the kind. MusicBrainz ids are version 4 GUIDs, so decoding puts
    /// the 4 back and recovers the original id.
    /// </summary>
    public static class MediaOffers
    {
        /// <summary>Price of one song, in Microsoft Points (the old US price).</summary>
        public const int TrackPoints = 79;

        /// <summary>Most an album costs, in Microsoft Points.</summary>
        public const int MaxAlbumPoints = 800;

        public const string PointsCurrency = "MPT";

        static readonly byte[] s_salt =
        {
            0x5a, 0x75, 0x6e, 0x65, 0x4f, 0x66, 0x0f, 0x07,   // byte 7 keeps its high nibble clear
            0x3c, 0x91, 0x2e, 0xd4, 0x68, 0xb3, 0x17, 0xa5,
        };

        public static int AlbumPoints(int trackCount) =>
            trackCount <= 0 ? MaxAlbumPoints : Math.Min(trackCount * TrackPoints, MaxAlbumPoints);

        public static Guid Encode(Guid mediaId, MediaOfferKind kind)
        {
            var b = mediaId.ToByteArray();
            for (int i = 0; i < b.Length; i++)
                b[i] ^= s_salt[i];
            b[7] = (byte)((b[7] & 0x0F) | ((int)kind << 4));
            return new Guid(b);
        }

        // Guid.TryParse does not exist on net35, one of this library's targets.
        private static bool TryParseGuid(string value, out Guid id)
        {
#if NET35
            id = Guid.Empty;
            if (value == null || value.Trim().Length == 0)
                return false;
            try { id = new Guid(value.Trim()); return true; }
            catch (FormatException) { return false; }
            catch (OverflowException) { return false; }
#else
            return Guid.TryParse(value, out id);
#endif
        }

        public static Guid Encode(string mediaId, MediaOfferKind kind) =>
            TryParseGuid(mediaId, out var id) ? Encode(id, kind) : Guid.Empty;

        /// <summary>
        /// Recovers the MusicBrainz id (or app id) and the kind from an offer or instance id. Accepts the
        /// "urn:uuid:" form the Zune software sometimes uses.
        /// </summary>
        public static bool TryDecode(string offerId, out Guid mediaId, out MediaOfferKind kind)
        {
            mediaId = Guid.Empty;
            kind = MediaOfferKind.Unknown;
            if (offerId == null || offerId.Trim().Length == 0)
                return false;
            offerId = offerId.Trim();
            if (offerId.StartsWith("urn:uuid:", StringComparison.OrdinalIgnoreCase))
                offerId = offerId.Substring(9);
            if (!TryParseGuid(offerId, out var id))
                return false;

            var b = id.ToByteArray();
            int k = b[7] >> 4;
            if (k < (int)MediaOfferKind.TrackPurchase || k > (int)MediaOfferKind.AppInstance)
                return false;
            b[7] = (byte)((b[7] & 0x0F) | 0x40);
            for (int i = 0; i < b.Length; i++)
                b[i] ^= s_salt[i];
            // The salt's high nibble at byte 7 is 0, so the version nibble comes back as 4.
            mediaId = new Guid(b);
            kind = (MediaOfferKind)k;
            return true;
        }
    }
}
