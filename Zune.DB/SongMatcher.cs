using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Zune.DB
{
    /// <summary>
    /// Matches a catalog song (artist, title, album, length) to a music file by its tags.
    /// Shared by the server's own music folder (catalog) and linked OneDrive libraries
    /// (federation indexes them, commerce prices them, catalog serves them).
    /// </summary>
    public static class SongMatcher
    {
        /// <summary>What a candidate file says about itself.</summary>
        public interface ICandidate
        {
            string? Artist { get; }
            string? AlbumArtist { get; }
            string? Album { get; }
            string? Title { get; }
            TimeSpan Duration { get; }
            string Extension { get; }
        }

        /// <summary>Lower case, no accents, no punctuation, no leading article, "and" for "&amp;".</summary>
        public static string Normalize(string? s)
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

        /// <summary>"Song (Remastered)" or "Song - Live" without the bracketed or dashed tail.</summary>
        public static string StripTail(string? title) =>
            Regex.Replace(title ?? "", @"\s*(\(.*?\)|\[.*?\]|\s-\s.*)\s*$", "");

        /// <summary>The keys a title is filed under: itself, and itself without its tail.</summary>
        public static IReadOnlyList<string> TitleKeys(string? title)
        {
            string key = Normalize(title);
            string shortKey = Normalize(StripTail(title));
            var keys = new List<string>(2);
            if (key.Length > 0)
                keys.Add(key);
            if (shortKey.Length > 0 && shortKey != key)
                keys.Add(shortKey);
            return keys;
        }

        /// <summary>"Queen" vs "Queen &amp; David Bowie"; articles are already dropped by <see cref="Normalize"/>.</summary>
        public static bool SameArtist(string want, string have)
        {
            if (want.Length == 0 || have.Length == 0)
                return false;
            return want == have || have.StartsWith(want + " ") || want.StartsWith(have + " ");
        }

        /// <summary>
        /// Picks the best file for a song among candidates with a matching title key: same
        /// artist (or album artist) required, then the same album, the exact title, the
        /// closest length, and MP3 over other formats. Null when no candidate qualifies.
        /// </summary>
        public static T? Pick<T>(IEnumerable<T> candidates, string? artist, string? title, string? album, TimeSpan duration)
            where T : class, ICandidate
        {
            string key = Normalize(title);
            string wantArtist = Normalize(artist);
            string wantAlbum = Normalize(album);
            var wantKeys = TitleKeys(title);
            return candidates
                .Where(e => SameArtist(wantArtist, Normalize(e.Artist)) || SameArtist(wantArtist, Normalize(e.AlbumArtist)))
                .Where(e => TitleKeys(e.Title).Intersect(wantKeys).Any())
                .OrderByDescending(e => wantAlbum.Length > 0 && Normalize(e.Album) == wantAlbum)
                .ThenBy(e => Normalize(e.Title) == key ? 0 : 1)
                .ThenBy(e => duration > TimeSpan.Zero && e.Duration > TimeSpan.Zero
                    ? Math.Abs((e.Duration - duration).TotalSeconds) : 0)
                .ThenBy(e => e.Extension == ".mp3" ? 0 : 1)
                .FirstOrDefault();
        }
    }
}
