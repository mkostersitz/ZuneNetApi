using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace Zune.Net.Catalog.Library
{
    /// <summary>
    /// The server owner's own music files, which are what a bought song downloads as.
    ///
    /// The folder (ZUNE_MUSIC_DIR, default /data/music) is scanned once, on first use: every
    /// MP3, WMA and M4A file is read for its artist, album and title tags (the folder layout
    /// Artist\Album\NN Title.ext fills in missing ones). WMA files under Windows Media DRM
    /// are skipped, since nothing can license them any more. A song from the catalog
    /// (MusicBrainz) is then matched to a file by artist and title, preferring the same
    /// album and the closest length. See docs/protocol/music-downloads.md.
    /// </summary>
    public static class MusicLibrary
    {
        public record Entry(string Path, string Artist, string AlbumArtist, string Album, string Title,
            TimeSpan Duration, string ContentType)
        {
            public string Extension => System.IO.Path.GetExtension(Path).ToLowerInvariant();
        }

        public static string Root =>
            Environment.GetEnvironmentVariable("ZUNE_MUSIC_DIR") is { Length: > 0 } dir ? dir : "/data/music";

        private static readonly object s_lock = new();
        private static Dictionary<string, List<Entry>> s_byTitle;
        private static int s_count, s_skippedDrm;

        public static ILogger Logger { get; set; }

        static readonly Dictionary<string, string> s_types = new(StringComparer.OrdinalIgnoreCase)
        {
            [".mp3"] = "audio/mpeg",
            [".wma"] = "audio/x-ms-wma",
            [".m4a"] = "audio/mp4",
        };

        // ASF Content Encryption Object and Extended Content Encryption Object, as they
        // appear on disk (little-endian GUIDs).
        static readonly byte[] s_asfEncryption = Guid.Parse("2211b3fb-bd23-11d2-b4b7-00a0c955fc6e").ToByteArray();
        static readonly byte[] s_asfExtEncryption = Guid.Parse("298ae614-2622-4c17-b935-dae07ee9289c").ToByteArray();

        public static (int Files, int SkippedDrm) Stats
        {
            get { Index(); return (s_count, s_skippedDrm); }
        }

        private static Dictionary<string, List<Entry>> Index()
        {
            if (s_byTitle != null)
                return s_byTitle;
            lock (s_lock)
            {
                if (s_byTitle != null)
                    return s_byTitle;

                var index = new Dictionary<string, List<Entry>>();
                int count = 0, drm = 0;
                if (Directory.Exists(Root))
                {
                    foreach (var path in Directory.EnumerateFiles(Root, "*", SearchOption.AllDirectories))
                    {
                        if (!s_types.TryGetValue(System.IO.Path.GetExtension(path), out var type))
                            continue;
                        try
                        {
                            if (type == "audio/x-ms-wma" && IsProtectedAsf(path))
                            {
                                drm++;
                                continue;
                            }
                            var entry = Read(path, type);
                            if (entry == null)
                                continue;
                            string key = Normalize(entry.Title);
                            if (key.Length == 0)
                                continue;
                            if (!index.TryGetValue(key, out var list))
                                index[key] = list = new();
                            list.Add(entry);
                            count++;
                        }
                        catch (Exception ex)
                        {
                            Logger?.LogWarning(ex, "music library: could not read {Path}", path);
                        }
                    }
                }
                s_count = count;
                s_skippedDrm = drm;
                Logger?.LogInformation("music library: {Count} songs in {Root} ({Drm} DRM files skipped)", count, Root, drm);
                return s_byTitle = index;
            }
        }

        private static bool IsProtectedAsf(string path)
        {
            // The encryption objects live in the ASF header, at the start of the file.
            var buffer = new byte[64 * 1024];
            int read;
            using (var stream = File.OpenRead(path))
                read = stream.Read(buffer, 0, buffer.Length);
            var span = buffer.AsSpan(0, read);
            return span.IndexOf(s_asfEncryption) >= 0 || span.IndexOf(s_asfExtEncryption) >= 0;
        }

        private static Entry Read(string path, string type)
        {
            // Folder layout: ...\Artist\Album\NN Title.ext
            var parts = System.IO.Path.GetRelativePath(Root, path).Split('/', '\\');
            string dirArtist = parts.Length >= 3 ? parts[^3] : null;
            string dirAlbum = parts.Length >= 2 ? parts[^2] : null;
            string fileTitle = Regex.Replace(System.IO.Path.GetFileNameWithoutExtension(path), @"^\d+[\s.\-_]*", "");

            string artist = null, albumArtist = null, album = null, title = null;
            TimeSpan duration = TimeSpan.Zero;
            try
            {
                using var file = TagLib.File.Create(path);
                artist = file.Tag.FirstPerformer;
                albumArtist = file.Tag.FirstAlbumArtist;
                album = file.Tag.Album;
                title = file.Tag.Title;
                duration = file.Properties?.Duration ?? TimeSpan.Zero;
            }
            catch (Exception ex)
            {
                Logger?.LogDebug(ex, "music library: no tags in {Path}", path);
            }

            return new Entry(path,
                Blank(artist) ? (Blank(albumArtist) ? dirArtist : albumArtist) : artist,
                Blank(albumArtist) ? dirArtist : albumArtist,
                Blank(album) ? dirAlbum : album,
                Blank(title) ? fileTitle : title,
                duration, type);
        }

        private static bool Blank(string s) => string.IsNullOrWhiteSpace(s);

        /// <summary>
        /// Finds the file for a song. Returns null when no file has the same title by the
        /// same artist.
        /// </summary>
        public static Entry Find(string artist, string title, string album, TimeSpan duration)
        {
            var index = Index();
            string key = Normalize(title);
            if (key.Length == 0)
                return null;

            index.TryGetValue(key, out var candidates);
            // "Song (Remastered)" or "Song - Live" against a plain "Song": also try the
            // title without its bracketed or dashed tail.
            string shortKey = Normalize(StripTail(title));
            if (shortKey != key && shortKey.Length > 0 && index.TryGetValue(shortKey, out var more))
                candidates = (candidates ?? new()).Concat(more).ToList();
            if (candidates == null || candidates.Count == 0)
                return null;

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

        private static bool SameArtist(string want, string have)
        {
            if (want.Length == 0 || have.Length == 0)
                return false;
            // "Queen" vs "Queen & David Bowie", "Alan Parsons Project" vs "The Alan Parsons
            // Project" (articles are dropped by Normalize).
            return want == have || have.StartsWith(want + " ") || want.StartsWith(have + " ");
        }

        private static string StripTail(string title) =>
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
    }
}
