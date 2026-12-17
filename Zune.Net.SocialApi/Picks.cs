using Microsoft.Extensions.Logging;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;
using System.Xml.Serialization;
using Zune.DB;
using Zune.DB.Models;
using Zune.Net.Helpers;
using Zune.Xml.Catalog;

namespace Zune.SocialApi
{
    /// <summary>
    /// The Picks tab in Marketplace (stats.zune.net/v4.0/members/{id}/recommendations/...).
    /// Built from the member's own plays and hearts: the artists they play and love most are
    /// the seeds, Last.fm's similar artists are the picks, and each pick's top album and songs
    /// fill the album and song lists.
    /// </summary>
    /// <remarks>
    /// The Zune client (ZuneMarketplaceResources Recommendations.uix) shows the "pick three
    /// artists" box only when these lists come back empty and the profile's play count is
    /// below a small threshold. Once plays were recorded, an empty answer turned the page into
    /// "No picks, listen to and rate more music", so the lists have to carry real picks.
    /// </remarks>
    public static class Picks
    {
        public const int SeedCount = 6;
        public const int ArtistCount = 12;
        public const int AlbumArtistCount = 10;
        public const int TracksPerArtist = 2;

        static readonly TimeSpan s_ttl = TimeSpan.FromHours(6);
        static readonly TimeSpan s_emptyTtl = TimeSpan.FromMinutes(10);
        static readonly ConcurrentDictionary<Guid, (DateTime Built, Task<PicksSet> Task)> s_cache = new();

        static readonly HashSet<string> s_notArtists = new(StringComparer.OrdinalIgnoreCase)
        {
            "", "various artists", "various", "unknown artist", "unknown", "soundtrack", "[unknown]",
        };

        public sealed class PicksSet
        {
            public DateTime Built { get; init; } = DateTime.UtcNow;
            public List<Artist> Artists { get; init; } = new();
            public List<Album> Albums { get; init; } = new();
            public List<Track> Tracks { get; init; } = new();
            /// <summary>Which seed artist each pick came from, by pick id.</summary>
            public Dictionary<string, string> Because { get; init; } = new();
            public bool IsEmpty => Artists.Count == 0 && Albums.Count == 0 && Tracks.Count == 0;
        }

        /// <summary>
        /// The member's picks. All four Picks queries arrive at once, so they share one build;
        /// a set is kept for six hours (ten minutes when it came out empty).
        /// </summary>
        public static Task<PicksSet> GetAsync(ZuneNetContext database, Member member, ILogger logger)
        {
            var now = DateTime.UtcNow;
            if (s_cache.TryGetValue(member.Id, out var entry))
            {
                bool done = entry.Task.IsCompletedSuccessfully;
                var ttl = done && entry.Task.Result.IsEmpty ? s_emptyTtl : s_ttl;
                if (!entry.Task.IsCompleted || (done && now - entry.Built < ttl))
                    return entry.Task;
            }
            var task = BuildAsync(database, member, logger);
            s_cache[member.Id] = (now, task);
            return task;
        }

        static async Task<PicksSet> BuildAsync(ZuneNetContext database, Member member, ILogger logger)
        {
            try
            {
                var plays = await database.GetPlaysAsync(member.Id, 2000);
                var loved = Controllers.MembersController.LovedSongs(await database.GetRatingsAsync(member.Id));
                var favorites = await database.GetFavoritesAsync(member.Id, 200);
                var lovedArtists = loved.Select(l => l.Artist).Concat(favorites.Select(f => f.Artist));

                var seeds = Seeds(plays.Select(p => p.Artist), lovedArtists);
                var known = new HashSet<string>(plays.Select(p => p.Artist).Concat(lovedArtists)
                    .Where(a => !string.IsNullOrWhiteSpace(a)).Select(Norm));
                logger.LogInformation("Picks for {Tag}: seeds {Seeds}", member.ZuneTag, string.Join(", ", seeds.Select(s => s.Name)));

                var set = await BuildFromSeedsAsync(seeds, known, logger);
                logger.LogInformation("Picks for {Tag}: {Artists} artists, {Albums} albums, {Tracks} songs",
                    member.ZuneTag, set.Artists.Count, set.Albums.Count, set.Tracks.Count);
                return set;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Picks for {Tag} failed", member.ZuneTag);
                return new PicksSet();
            }
        }

        static string Norm(string name) => (name ?? "").Trim().ToLowerInvariant();

        /// <summary>
        /// A MusicBrainz id: a random (version 4) GUID. Last.fm also hands out ids of its own,
        /// name-based version 3 GUIDs, that MusicBrainz and so the catalog can't look up.
        /// </summary>
        internal static bool IsMusicBrainzId(string text, out Guid id) =>
            Guid.TryParse(text, out id) && id != Guid.Empty && id.ToString("D")[14] == '4';

        /// <summary>
        /// The artists to base picks on: each play counts 1, each loved or favorite song 3.
        /// Compilations and unknown artists are left out.
        /// </summary>
        internal static List<(string Name, double Weight)> Seeds(IEnumerable<string> playedArtists, IEnumerable<string> lovedArtists)
        {
            var weights = new Dictionary<string, (string Name, double Weight)>();
            void Add(string artist, double w)
            {
                if (string.IsNullOrWhiteSpace(artist) || s_notArtists.Contains(artist.Trim()))
                    return;
                string key = Norm(artist);
                weights[key] = weights.TryGetValue(key, out var cur) ? (cur.Name, cur.Weight + w) : (artist.Trim(), w);
            }
            foreach (var a in playedArtists) Add(a, 1);
            foreach (var a in lovedArtists) Add(a, 3);
            return weights.Values.OrderByDescending(v => v.Weight).ThenBy(v => v.Name, StringComparer.OrdinalIgnoreCase)
                .Take(SeedCount).ToList();
        }

        /// <summary>
        /// Similar artists of every seed, ranked: a pick near the top of a heavily played seed's
        /// list scores most, and one similar to several seeds adds up and is credited to the seed
        /// it matches best. The result takes the seeds in turn. Artists the member already plays
        /// are skipped, and so are picks without a MusicBrainz id (the catalog needs one).
        /// </summary>
        internal static List<(string Name, Guid Mbid, string Because, double Score)> RankSimilar(
            IReadOnlyList<(string Name, double Weight)> seeds,
            IReadOnlyList<IReadOnlyList<(string Name, string Mbid)>> similarPerSeed,
            ISet<string> known)
        {
            var scores = new Dictionary<Guid, (string Name, string Because, double Score, double Best)>();
            double maxWeight = seeds.Count > 0 ? seeds.Max(s => s.Weight) : 1;
            for (int s = 0; s < seeds.Count && s < similarPerSeed.Count; s++)
            {
                var list = similarPerSeed[s];
                for (int i = 0; i < list.Count; i++)
                {
                    var (name, mbidText) = list[i];
                    if (string.IsNullOrWhiteSpace(name) || known.Contains(Norm(name)) || s_notArtists.Contains(name.Trim()))
                        continue;
                    if (!IsMusicBrainzId(mbidText, out var mbid))
                        continue;
                    double part = (0.5 + 0.5 * seeds[s].Weight / maxWeight) * (1.0 - (double)i / Math.Max(list.Count, 1));
                    if (scores.TryGetValue(mbid, out var cur))
                        scores[mbid] = (cur.Name, part > cur.Best ? seeds[s].Name : cur.Because, cur.Score + part, Math.Max(part, cur.Best));
                    else
                        scores[mbid] = (name, seeds[s].Name, part, part);
                }
            }
            // Take the seeds in turn (best pick of each first), so one heavily played artist
            // doesn't fill the whole list.
            var perSeed = scores
                .Select(kv => (kv.Value.Name, Mbid: kv.Key, kv.Value.Because, kv.Value.Score))
                .GroupBy(p => p.Because)
                .OrderBy(g => seeds.ToList().FindIndex(s => s.Name == g.Key))
                .Select(g => g.OrderByDescending(p => p.Score).ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList())
                .ToList();
            var result = new List<(string Name, Guid Mbid, string Because, double Score)>();
            for (int round = 0; perSeed.Any(l => l.Count > round); round++)
                foreach (var list in perSeed)
                    if (list.Count > round)
                        result.Add(list[round]);
            return result;
        }

        static async Task<PicksSet> BuildFromSeedsAsync(List<(string Name, double Weight)> seeds, ISet<string> known, ILogger logger)
        {
            var set = new PicksSet();
            if (seeds.Count == 0)
                return set;

            var similar = new List<IReadOnlyList<(string, string)>>();
            foreach (var seed in seeds)
            {
                try
                {
                    var response = await LastFM._client.Artist.GetSimilarAsync(seed.Name, autocorrect: true, limit: 20);
                    similar.Add(response.Select(a => (a.Name, a.Mbid)).ToList());
                }
                catch (Exception ex)
                {
                    logger.LogInformation("Picks: Last.fm similar artists for {Seed} failed: {Error}", seed.Name, ex.Message);
                    similar.Add(Array.Empty<(string, string)>());
                }
            }

            var ranked = RankSimilar(seeds, similar, known).Take(ArtistCount).ToList();
            var updated = DateTime.UtcNow;

            foreach (var (name, mbid, because, score) in ranked)
            {
                var artist = new Artist
                {
                    Id = mbid.ToString(),
                    Title = name,
                    SortTitle = name,
                    SortName = name,
                    Popularity = Math.Round(score, 3),
                    Updated = updated,
                };
                set.Artists.Add(artist);
                set.Because[artist.Id] = because;
            }

            await AddArtistImagesAsync(set.Artists, logger);

            foreach (var artist in set.Artists.Take(AlbumArtistCount))
            {
                var mini = new MiniArtist { Id = Guid.Parse(artist.Id), Title = artist.Title?.Value };
                string because = set.Because[artist.Id];
                try
                {
                    var albums = await LastFM._client.Artist.GetTopAlbumsAsync(artist.Title?.Value, autocorrect: true, page: 1, itemsPerPage: 5);
                    var top = albums.FirstOrDefault(a => IsMusicBrainzId(a.Mbid, out _)
                        && !string.IsNullOrWhiteSpace(a.Name) && a.Name != "(null)");
                    if (top != null)
                    {
                        var album = new Album
                        {
                            Id = Guid.Parse(top.Mbid).ToString(),
                            Title = top.Name,
                            SortTitle = top.Name,
                            PrimaryArtist = mini,
                            Artists = new() { mini },
                            Images = new() { new() { Id = Guid.Parse(top.Mbid) } },
                            Popularity = top.PlayCount ?? 0,
                            Updated = updated,
                        };
                        MusicBrainz.AddDefaultRights(ref album);
                        set.Albums.Add(album);
                        set.Because[album.Id] = because;
                        artist.AlbumImage = new() { Id = Guid.Parse(top.Mbid) };
                    }
                }
                catch (Exception ex)
                {
                    logger.LogInformation("Picks: Last.fm top albums for {Artist} failed: {Error}", artist.Title, ex.Message);
                }

                try
                {
                    var tracks = await LastFM._client.Artist.GetTopTracksAsync(artist.Title?.Value, autocorrect: true, page: 1, itemsPerPage: 6);
                    foreach (var t in tracks.Where(t => IsMusicBrainzId(t.Mbid, out _)
                                 && !string.IsNullOrWhiteSpace(t.Name)).Take(TracksPerArtist))
                    {
                        var track = new Track
                        {
                            Id = Guid.Parse(t.Mbid).ToString(),
                            Title = t.Name,
                            SortTitle = t.Name,
                            PrimaryArtist = mini,
                            AlbumArtist = mini,
                            Artists = new() { mini },
                            Duration = t.Duration ?? TimeSpan.Zero,
                            Popularity = t.PlayCount ?? 0,
                            Updated = updated,
                        };
                        MusicBrainz.AddDefaultRights(ref track);
                        set.Tracks.Add(track);
                        set.Because[track.Id] = because;
                    }
                }
                catch (Exception ex)
                {
                    logger.LogInformation("Picks: Last.fm top songs for {Artist} failed: {Error}", artist.Title, ex.Message);
                }
            }

            // Interleave the songs so one artist's songs don't sit together.
            var order = set.Tracks.Select((t, i) => (t, i)).OrderBy(x => x.i % TracksPerArtist).ThenBy(x => x.i).Select(x => x.t).ToList();
            set.Tracks.Clear();
            set.Tracks.AddRange(order);
            return set;
        }

        /// <summary>Artist photos, the same way the catalog's artist pages get them (Discogs via Wikidata).</summary>
        static async Task AddArtistImagesAsync(List<Artist> artists, ILogger logger)
        {
            if (artists.Count == 0)
                return;
            try
            {
                var mapper = new IdMapper();
                var ids = await mapper.BatchGetArtistIdsAsync(artists.Select(a => Guid.Parse(a.Id)).ToList(), WikidataProperty.MBArtistId)
                    .ToListAsync();
                foreach (var artist in artists)
                {
                    var map = ids.FirstOrDefault(m => m.MusicBrainz == Guid.Parse(artist.Id) && m.Discogs != null);
                    if (map != null && int.TryParse(map.Discogs, out var dc))
                        artist.Images = new() { new() { Id = new Guid(dc, 0, 0, new byte[8]) } };
                }
            }
            catch (Exception ex)
            {
                logger.LogInformation("Picks: artist images failed: {Error}", ex.Message);
            }
        }

        static readonly XNamespace Atom = global::Atom.Constants.ATOM_NAMESPACE;

        /// <summary>
        /// The Atom feed for one Picks list. The client reads /feed/updated and /feed/entry, and
        /// in each entry the item under /artist, /album or /track (catalog elements, as in the
        /// catalog's own feeds) plus /context (RecommendationsData schema).
        /// </summary>
        public static string ToFeedXml(PicksSet set, string kind, string selfUrl)
        {
            var feed = new XElement(Atom + "feed",
                new XElement(Atom + "title", new XAttribute("type", "text"), kind),
                new XElement(Atom + "updated", set.Built.ToString("o")),
                new XElement(Atom + "id", "tag:stats.zune.net,2026:" + selfUrl));

            IEnumerable<(string Id, string Title, XElement Item)> items = kind.ToLowerInvariant() switch
            {
                "artists" => set.Artists.Select(a => (a.Id, a.Title?.Value, ArtistItem(a))),
                "albums" => set.Albums.Select(a => (a.Id, a.Title?.Value, Item(a, "album"))),
                "tracks" => set.Tracks.Select(t => (t.Id, t.Title?.Value, Item(t, "track"))),
                _ => Enumerable.Empty<(string, string, XElement)>(),
            };

            foreach (var (id, title, item) in items)
            {
                set.Because.TryGetValue(id, out var because);
                feed.Add(new XElement(Atom + "entry",
                    new XElement(Atom + "title", new XAttribute("type", "text"), title ?? ""),
                    new XElement(Atom + "updated", set.Built.ToString("o")),
                    new XElement(Atom + "id", "urn:uuid:" + id),
                    item,
                    new XElement(Atom + "reasons",
                        new XElement(Atom + "reason",
                            new XElement(Atom + "description", because != null ? $"Because you listen to {because}" : ""))),
                    new XElement(Atom + "context", "picks")));
            }

            var doc = new XDocument(new XDeclaration("1.0", "utf-8", null), feed);
            var sb = new StringBuilder();
            using (var w = new Utf8StringWriter(sb))
                doc.Save(w, SaveOptions.DisableFormatting);
            return sb.ToString();
        }

        /// <summary>
        /// An artist as the Picks feed nests it: RecommendedArtist reads the name from
        /// /artist/name and the photo from /artist/image/id, where catalog entries have title.
        /// </summary>
        internal static XElement ArtistItem(Artist artist)
        {
            var el = Item(artist, "artist");
            el.AddFirst(new XElement(Atom + "name", artist.Title?.Value ?? ""));
            return el;
        }

        static readonly ConcurrentDictionary<Type, XmlSerializer> s_serializers = new();

        /// <summary>A catalog object as the element the Picks feeds nest it in (artist, album, track).</summary>
        internal static XElement Item<T>(T media, string name)
        {
            var ser = s_serializers.GetOrAdd(typeof(T), t => new XmlSerializer(t, global::Atom.Constants.ATOM_NAMESPACE));
            var doc = new XDocument();
            using (var w = doc.CreateWriter())
            {
                var ns = new XmlSerializerNamespaces();
                ns.Add("", global::Atom.Constants.ATOM_NAMESPACE);
                ser.Serialize(w, media, ns);
            }
            var el = doc.Root;
            el.Remove();
            el.Name = Atom + name;
            // Only the default Atom namespace, so the nested element reads like the rest of the feed.
            el.Attributes().Where(a => a.IsNamespaceDeclaration).Remove();
            foreach (var e in el.DescendantsAndSelf())
                if (e.Name.Namespace == XNamespace.None)
                    e.Name = Atom + e.Name.LocalName;
            return el;
        }

        sealed class Utf8StringWriter : StringWriter
        {
            public Utf8StringWriter(StringBuilder sb) : base(sb) { }
            public override Encoding Encoding => Encoding.UTF8;
        }
    }
}
