using Atom.Xml;
using MetaBrainz.MusicBrainz;
using MetaBrainz.MusicBrainz.Interfaces.Entities;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Zune.Xml.Catalog;

namespace Zune.Net.Helpers
{
    public partial class MusicBrainz
    {
        private static readonly Guid ARTIST_VARIOUSARTISTS = new("89ad4ac3-39f7-470e-963a-56509c546377");
        private static readonly Guid ARTIST_NOARTIST = new("eec63d3c-3b81-4ad4-b1e4-7c147d4d2b61");
        private static readonly Guid ARTIST_UNKNOWN = new("125ec42a-7229-4250-afc5-e057484327fe");
        private static readonly Guid LABEL_NOLABEL = new("157afde4-4bf5-4039-8ad2-5a15acc85176");

        public static Feed<Artist> SearchArtists(string query, string requestPath)
        {
            var results = FindPage(() => _query.FindArtists(query, SearchPageSize, null, true).Results);
            var updated = DateTime.Now;
            Feed<Artist> feed = new()
            {
                Id = "artists",
                Title = "artists",
                Links = { new(requestPath) },
                Updated = updated,
                Entries = new()
            };

            // Add results to feed
            foreach (var result in results)
            {
                if (feed.Entries.Count == 40) break;

                var mb_rec = result.Item;
                feed.Entries.Add(MBArtistToArtist(mb_rec, updated: updated));
            }

            return feed;
        }

        public static Artist GetArtistByMBID(Guid mbid)
        {
            var mb_artist = _query.LookupArtist(mbid, Include.Releases | Include.Recordings);
            return MBArtistToArtist(mb_artist);
        }

        public static async IAsyncEnumerable<Track> GetArtistTracksByMBID(Guid mbid, int? pageSize = null)
        {
            var results = _query.BrowseAllArtistRecordings(mbid,
                inc: Include.ArtistCredits | Include.ReleaseRelationships,
                pageSize: pageSize);

            await foreach (var recording in results.AsAsyncEnumerable())
                yield return MBRecordingToTrack(recording);
        }

        public static async IAsyncEnumerable<Album> GetArtistAlbumsByMBID(Guid mbid, int? pageSize = null)
        {
            var results = _query.BrowseAllArtistReleases(mbid,
                inc: Include.ArtistCredits | Include.ReleaseRelationships,
                pageSize: pageSize);

            await foreach (var release in results.AsAsyncEnumerable())
                yield return MBReleaseToAlbum(release);
        }

        /// <summary>
        /// An artist's albums and EPs, one per release group (MusicBrainz lists every
        /// edition and reissue as its own release, so the first page of releases was 20
        /// copies of the oldest records). Picks the edition with front cover art, then the
        /// earliest, and dates the album by its group's first release.
        /// </summary>
        public static async Task<List<Album>> GetArtistAlbumGroupsAsync(Guid mbid, int maxReleases = 500)
        {
            var groups = new Dictionary<Guid, IRelease>();
            var order = new List<Guid>();
            var results = _query.BrowseAllArtistReleases(mbid, pageSize: 100,
                inc: Include.ArtistCredits | Include.ReleaseGroups,
                type: ReleaseType.Album | ReleaseType.EP, status: ReleaseStatus.Official);
            int seen = 0;
            await foreach (var release in results.AsAsyncEnumerable())
            {
                if (++seen > maxReleases)
                    break;
                // Only the artist's own records, not ones they appear on.
                if (release.ArtistCredit is not { Count: > 0 } || release.ArtistCredit[0].Artist?.Id != mbid)
                    continue;
                var key = release.ReleaseGroup?.Id ?? release.Id;
                if (!groups.TryGetValue(key, out var current))
                {
                    groups[key] = release;
                    order.Add(key);
                }
                else if (IsBetterEdition(release, current))
                {
                    groups[key] = release;
                }
            }

            return order.Select(key =>
            {
                var release = groups[key];
                var album = MBReleaseToAlbum(release);
                var first = release.ReleaseGroup?.FirstReleaseDate?.NearestDate;
                if (first is { } date && date != default)
                    album.ReleaseDate = date;
                return album;
            }).ToList();
        }

        private static bool IsBetterEdition(IRelease candidate, IRelease current)
        {
            bool candidateArt = candidate.CoverArtArchive?.Front == true;
            bool currentArt = current.CoverArtArchive?.Front == true;
            if (candidateArt != currentArt)
                return candidateArt;
            var a = candidate.Date?.NearestDate ?? DateTime.MaxValue;
            var b = current.Date?.NearestDate ?? DateTime.MaxValue;
            return a < b;
        }

        public static Artist MBArtistToArtist(IArtist mb_artist, DateTime? updated = null)
        {
            updated ??= DateTime.Now;
            Artist artist = new()
            {
                Id = mb_artist.Id.ToString(),
                Title = mb_artist.Name,
                SortTitle = mb_artist.SortName, 
                SortName = mb_artist.SortName,
                IsVariousArtist = mb_artist.Id == ARTIST_VARIOUSARTISTS,
                BiographyLink = $"https://catalog.zunes.me/v3.2/en-US/music/artist/{mb_artist.Id}/biography",
                Updated = updated.Value,
            };

            if (mb_artist.Genres != null && mb_artist.Genres.Count > 0)
            {
                var mb_genre = mb_artist.Genres.MaxBy(g => g.VoteCount ?? 0);
                if (mb_genre != null)
                    artist.PrimaryGenre = MBGenreToGenre(mb_genre);

                artist.Genres ??= new();
                foreach (var genre in mb_artist.Genres)
                    artist.Genres.Add(MBGenreToGenre(genre));
            }

            if (mb_artist.Releases != null && mb_artist.Releases.Count > 0)
            {
                var mb_release = mb_artist.Releases.MaxBy(rel => rel.Date);
                artist.AlbumImage = new()
                {
                    Id = mb_release.Id
                };
            }

            return artist;
        }

        public static MiniArtist MBNameCreditToMiniArtist(INameCredit mb_credit)
        {
            return new()
            {
                Id = mb_credit.Artist.Id,
                Title = mb_credit.Name
            };
        }

        public static MiniArtist MBArtistToMiniArtist(IArtist mb_artist)
        {
            return new()
            {
                Id = mb_artist.Id,
                Title = mb_artist.Name
            };
        }
    }
}
