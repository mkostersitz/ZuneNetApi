using System;
using System.Collections.Concurrent;
using System.Threading.Tasks;
using Zune.DB.Models;
using Zune.Net.Helpers;

namespace Zune.SocialApi
{
    /// <summary>
    /// Title, artist and album of a song, looked up by its catalog id (a MusicBrainz recording
    /// id). Zune's usage reports name only the song's id, but the profile's Recently Played
    /// and Most Played Artists lists need the names.
    /// </summary>
    public class PlayDetails
    {
        public string Title { get; init; }
        public string Artist { get; init; }
        public Guid ArtistId { get; init; }
        public string Album { get; init; }
        public Guid AlbumId { get; init; }

        static readonly ConcurrentDictionary<Guid, PlayDetails> s_cache = new();

        /// <summary>The song's details, or null when the lookup fails.</summary>
        public static async Task<PlayDetails> LookupAsync(Guid mediaId)
        {
            if (mediaId == Guid.Empty)
                return null;
            if (s_cache.TryGetValue(mediaId, out var cached))
                return cached;
            try
            {
                var track = await Task.Run(() => MusicBrainz.GetTrackByMBID(mediaId));
                if (track == null || string.IsNullOrEmpty(track.Title?.Value))
                    return null;
                var info = new PlayDetails
                {
                    Title = track.Title.Value,
                    Artist = track.PrimaryArtist?.Title,
                    ArtistId = track.PrimaryArtist?.Id ?? Guid.Empty,
                    Album = track.Album?.Title,
                    AlbumId = track.Album?.Id ?? Guid.Empty,
                };
                s_cache[mediaId] = info;
                return info;
            }
            catch (Exception)
            {
                // MusicBrainz busy or the id is unknown; try again on a later request.
                return null;
            }
        }

        public void ApplyTo(FavoriteTrack fav)
        {
            fav.Title = Title;
            fav.Artist = Artist;
            fav.ArtistId = ArtistId;
            fav.Album = Album;
            fav.AlbumId = AlbumId;
        }

        public void ApplyTo(PlayRecord play)
        {
            play.Title = Title;
            play.Artist = Artist;
            play.ArtistId = ArtistId;
            play.Album = Album;
            play.AlbumId = AlbumId;
        }
    }
}
