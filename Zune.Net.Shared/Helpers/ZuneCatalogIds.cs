using System;

namespace Zune.Net.Helpers
{
    /// <summary>
    /// Tells apart the two kinds of ids the Zune software sends to catalog.zune.net.
    /// </summary>
    /// <remarks>
    /// Ids this server hands out are MusicBrainz ids, which are random (version 4) GUIDs.
    /// Ids that come from the user's own collection were written into the files by
    /// Microsoft's marketplace years ago, and Microsoft made those as time-based
    /// (version 1) GUIDs, for example <c>xxxxxxxx-0200-11db-89ca-0019b92a3933</c>.
    /// The Zune software asks for those under /v3.0/ when an artist is opened from the
    /// collection. Nothing maps them to MusicBrainz, so looking them up there only
    /// fails (404, or an error body), and the catalog answers them with empty data.
    /// See docs/protocol/catalog-artist.md.
    /// </remarks>
    public static class ZuneCatalogIds
    {
        /// <summary>True for an id from Microsoft's old Zune catalog (a version 1 GUID).</summary>
        public static bool IsLegacyMicrosoftId(Guid id)
        {
            // The version is the high nibble of the 7th byte in RFC 4122 order, which is
            // byte 7 in .NET's mixed-endian layout.
            var bytes = id.ToByteArray();
            return (bytes[7] >> 4) == 1;
        }
    }
}
