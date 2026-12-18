using System;
using MongoDB.Bson.Serialization.Attributes;

namespace Zune.DB.Models
{
    public static class OneDriveKind
    {
        public const string Music = "music";
        public const string Photo = "photo";
        public const string Video = "video";
        /// <summary>A folder inside an indexed folder, kept so files without tags can borrow folder names.</summary>
        public const string Folder = "folder";
    }

    public static class OneDriveMatch
    {
        /// <summary>A MusicBrainz recording was found for the song.</summary>
        public const string Matched = "matched";
        /// <summary>MusicBrainz has nothing close enough.</summary>
        public const string NotFound = "none";
        /// <summary>The lookup failed (MusicBrainz busy); tried again later.</summary>
        public const string Error = "error";
        /// <summary>Not worth a lookup: no title or artist, or a DRM-protected file.</summary>
        public const string Skipped = "skipped";
    }

    /// <summary>
    /// One file (or folder) from a Zune account's linked OneDrive, as indexed by the Linked
    /// Accounts service (Zune.Net.Federation). Commerce prices songs the account already has
    /// at 0 points and lists them as downloadable; catalog streams them from OneDrive.
    /// Extra elements are ignored: federation writes these documents and may be built from
    /// newer code than catalog and commerce, which read them.
    /// </summary>
    [BsonIgnoreExtraElements]
    public class OneDriveItem : SongMatcher.ICandidate
    {
        /// <summary><c>{userName}|{driveItemId}</c>.</summary>
        [BsonId]
        public string Id { get; set; } = null!;

        /// <summary>Zune sign-in name, normalized.</summary>
        public string UserName { get; set; } = null!;
        public Guid MemberId { get; set; }

        /// <summary>OneDrive drive item id.</summary>
        public string ItemId { get; set; } = null!;
        public string? ParentId { get; set; }

        /// <summary><see cref="OneDriveKind"/>.</summary>
        public string Kind { get; set; } = null!;

        public string Name { get; set; } = null!;
        public long Size { get; set; }
        public string? MimeType { get; set; }
        public DateTime? Modified { get; set; }

        // Song tags, from OneDrive's audio facet (or the folder names Artist/Album/NN Title).
        public string? Artist { get; set; }
        public string? AlbumArtist { get; set; }
        public string? Album { get; set; }
        public string? Title { get; set; }
        public int TrackNumber { get; set; }
        public int Year { get; set; }
        public string? Genre { get; set; }
        public long DurationMs { get; set; }

        /// <summary>Normalized title keys (<see cref="SongMatcher.TitleKeys"/>), for lookups.</summary>
        public string[] TitleKeys { get; set; } = Array.Empty<string>();

        /// <summary>A WMA file under Windows Media DRM: nothing can license it, so it is never served.</summary>
        public bool Protected { get; set; }
        public bool ProtectionChecked { get; set; }

        /// <summary>
        /// The file's own tags were read for MusicBrainz ids (Picard and other taggers write
        /// them; OneDrive's audio facet doesn't carry them). Read again when the file changes.
        /// </summary>
        public bool TagsChecked { get; set; }

        // MusicBrainz match, so the song can be listed in purchase history.
        public string? MatchState { get; set; }
        public DateTime? MatchedAt { get; set; }
        public Guid? RecordingId { get; set; }
        public Guid? ReleaseId { get; set; }
        public string? ReleaseTitle { get; set; }
        public Guid? ArtistId { get; set; }
        public string? ArtistName { get; set; }

        public DateTime Indexed { get; set; }

        [BsonIgnore]
        public TimeSpan Duration => TimeSpan.FromMilliseconds(DurationMs);

        [BsonIgnore]
        public string Extension => System.IO.Path.GetExtension(Name ?? "").ToLowerInvariant();

        public static string MakeId(string userName, string itemId) => $"{userName}|{itemId}";

        /// <summary>Audio formats the Zune software plays, by extension.</summary>
        public static string? AudioContentType(string extension) => extension switch
        {
            ".mp3" => "audio/mpeg",
            ".wma" => "audio/x-ms-wma",
            ".m4a" => "audio/mp4",
            _ => null,
        };
    }
}
