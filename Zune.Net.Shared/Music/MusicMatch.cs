using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Zune.Net.Music
{
    /// <summary>
    /// Matches a catalog song (MusicBrainz artist, title, album, length) to one of the user's
    /// own music files. Shared by the server's music folder (catalog MusicLibrary) and the
    /// OneDrive index (federation), so both pick files the same way. See
    /// docs/protocol/music-downloads.md.
    /// </summary>
    public static class MusicMatch
    {
        /// <summary>What a file says about itself (tags, or the folder layout when tags are missing).</summary>
        public interface ICandidate
        {
            string Artist { get; }
            string AlbumArtist { get; }
            string Album { get; }
            string Title { get; }
            TimeSpan Duration { get; }
            string Extension { get; }
        }

        /// <summary>The keys a song's title is indexed under: the title, and the title without a "(Live)" or " - Remastered" tail.</summary>
        public static IEnumerable<string> TitleKeys(string title)
        {
            string key = Normalize(title);
            if (key.Length > 0)
                yield return key;
            string shortKey = Normalize(StripTail(title));
            if (shortKey.Length > 0 && shortKey != key)
                yield return shortKey;
        }

        /// <summary>
        /// The best file for a song from candidates sharing one of its title keys: same artist
        /// (or album artist) first required, then the same album, the exact title, the closest
        /// length, and MP3 over other formats. Null when no candidate is by the same artist.
        /// </summary>
        public static T Best<T>(IEnumerable<T> candidates, string artist, string title, string album, TimeSpan duration)
            where T : class, ICandidate
        {
            string key = Normalize(title);
            string wantArtist = Normalize(artist);
            string wantAlbum = Normalize(album);
            return candidates
                .Where(e => SameArtist(wantArtist, Normalize(e.Artist)) || SameArtist(wantArtist, Normalize(e.AlbumArtist)))
                .OrderByDescending(e => wantAlbum.Length > 0 && Normalize(e.Album) == wantAlbum)
                .ThenBy(e => Normalize(e.Title) == key ? 0 : 1)
                .ThenBy(e => duration > TimeSpan.Zero && e.Duration > TimeSpan.Zero
                    ? Math.Abs((e.Duration - duration).TotalSeconds) : 0)
                .ThenBy(e => e.Extension == ".mp3" ? 0 : 1)
                .FirstOrDefault();
        }

        public static bool SameArtist(string want, string have)
        {
            if (want.Length == 0 || have.Length == 0)
                return false;
            // "Queen" vs "Queen & David Bowie", "Alan Parsons Project" vs "The Alan Parsons
            // Project" (articles are dropped by Normalize).
            return want == have || have.StartsWith(want + " ") || want.StartsWith(have + " ");
        }

        public static string StripTail(string title) =>
            Regex.Replace(title ?? "", @"\s*(\(.*?\)|\[.*?\]|\s-\s.*)\s*$", "");

        /// <summary>Lower case, no accents, no punctuation, no leading article, "and" for "&amp;".</summary>
        public static string Normalize(string s)
        {
            if (string.IsNullOrWhiteSpace(s))
                return "";
            s = s.Normalize(NormalizationForm.FormD);
            var sb = new StringBuilder(s.Length);
            foreach (char c in s)
            {
                var cat = CharUnicodeInfo.GetUnicodeCategory(c);
                if (cat == UnicodeCategory.NonSpacingMark)
                    continue;
                if (c == '&' || c == '+')
                    sb.Append(" and ");
                else if (char.IsLetterOrDigit(c))
                    sb.Append(char.ToLowerInvariant(c));
                else if (c == '\'' || c == '’')
                    continue;
                else
                    sb.Append(' ');
            }
            var words = sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
            if (words.Count > 1 && (words[0] == "the" || words[0] == "a"))
                words.RemoveAt(0);
            return string.Join(' ', words);
        }

        /// <summary>"01 Title", "01. Title", "01 - Title" → "Title".</summary>
        public static string TitleFromFileName(string fileNameWithoutExtension) =>
            Regex.Replace(fileNameWithoutExtension ?? "", @"^\d+[\s.\-_]*", "");

        // ASF Content Encryption Object and Extended Content Encryption Object, as they
        // appear on disk (little-endian GUIDs).
        static readonly byte[] s_asfEncryption = Guid.Parse("2211b3fb-bd23-11d2-b4b7-00a0c955fc6e").ToByteArray();
        static readonly byte[] s_asfExtEncryption = Guid.Parse("298ae614-2622-4c17-b935-dae07ee9289c").ToByteArray();

        /// <summary>
        /// True when the start of a WMA file (its ASF header) carries Windows Media DRM. Nothing
        /// can license those any more (Microsoft's license servers are gone).
        /// </summary>
        public static bool IsProtectedAsf(ReadOnlySpan<byte> header) =>
            header.IndexOf(s_asfEncryption) >= 0 || header.IndexOf(s_asfExtEncryption) >= 0;
    }
}
