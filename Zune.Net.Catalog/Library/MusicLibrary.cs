using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Extensions.Logging;
using Zune.Net.Music;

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
            TimeSpan Duration, string ContentType) : MusicMatch.ICandidate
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
            return MusicMatch.IsProtectedAsf(buffer.AsSpan(0, read));
        }

        private static Entry Read(string path, string type)
        {
            // Folder layout: ...\Artist\Album\NN Title.ext
            var parts = System.IO.Path.GetRelativePath(Root, path).Split('/', '\\');
            string dirArtist = parts.Length >= 3 ? parts[^3] : null;
            string dirAlbum = parts.Length >= 2 ? parts[^2] : null;
            string fileTitle = MusicMatch.TitleFromFileName(System.IO.Path.GetFileNameWithoutExtension(path));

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
            // "Song (Remastered)" or "Song - Live" against a plain "Song": the title without
            // its bracketed or dashed tail also counts.
            var candidates = MusicMatch.TitleKeys(title)
                .SelectMany(k => index.TryGetValue(k, out var list) ? list : Enumerable.Empty<Entry>())
                .ToList();
            return candidates.Count == 0 ? null : MusicMatch.Best(candidates, artist, title, album, duration);
        }

        /// <summary>Lower case, no accents, no punctuation, no leading article, "and" for "&amp;".</summary>
        public static string Normalize(string s) => MusicMatch.Normalize(s);
    }
}
