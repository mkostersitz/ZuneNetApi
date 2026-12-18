using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Flurl;
using Flurl.Http;
using Newtonsoft.Json.Linq;
using Zune.Xml.Catalog;

namespace Zune.Net.Helpers;

public static class ListenBrainz
{
    public const string API_URL = "https://api.listenbrainz.org";

    public delegate string GetImageUrl(string caaReleaseMbid);

    public static async Task<List<Album>> ExploreFreshReleases(int days, string sort, bool future, int limit, GetImageUrl getImageUrl)
    {
        var response = await $"{API_URL}/1/explore/fresh-releases"
            .SetQueryParam("days", days)
            .SetQueryParam("sort", sort)
            .SetQueryParam("future", future)
            .WithHeader("User-Agent", "Zune/4.8")
            .GetJsonAsync<JObject>();

        var lb_releases = response["payload"]!["releases"]!;
        List<Album> albums = new(limit);

        foreach (var lb_release in lb_releases.Take(limit))
        {
            var artistName = lb_release.Value<string>("artist_credit_name");
            var artistMbids = lb_release["artist_mbids"]!.ToObject<List<Guid>>();
            var releaseMbid = lb_release.Value<string>("release_mbid");
            var releaseName = lb_release.Value<string>("release_name");
            var caaReleaseMbid = lb_release.Value<string>("caa_release_mbid");
            var releaseDate = lb_release.Value<DateTime>("release_date");
            var listenCount = lb_release.Value<int>("listen_count");
            
            // ListenBrainz combines all credited artists into the name field in alphabetical order,
            // which doesn't necessarily match the order of the artist MBIDs

            Album album = new()
            {
                Title = releaseName,
                Id = releaseMbid,
                ReleaseDate = releaseDate,
                PrimaryArtist = new MiniArtist
                {
                    Id = artistMbids[0],
                    Title = artistName,
                },
                Popularity = listenCount,
            };

            if (caaReleaseMbid is not null)
            {
                album.Images =
                [
                    new Image
                    {
                        Id = new Guid(caaReleaseMbid),
                        Instances =
                        [
                            new ImageInstance
                            {
                                Id = new Guid(caaReleaseMbid),
                                Url = getImageUrl(caaReleaseMbid)
                            }
                        ]
                    }
                ];
            }
            
            albums.Add(album);
        }

        return albums;
    }
    
    /// <summary>
    /// An artist's most listened songs (ListenBrainz's top recordings), best first. One
    /// request, no MusicBrainz: MusicBrainz's own list of an artist's recordings is in no
    /// useful order (it starts with things like "[end credits]").
    /// </summary>
    public static async Task<List<Track>> GetTopRecordingsForArtist(Guid artistMbid, int limit)
    {
        var response = await $"{API_URL}/1/popularity/top-recordings-for-artist/{artistMbid}"
            .WithHeader("User-Agent", "Zune/4.8")
            .WithTimeout(TimeSpan.FromSeconds(15))
            .GetJsonAsync<List<JObject>>();

        var tracks = new List<Track>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in response)
        {
            if (!Guid.TryParse(entry["recording_mbid"]?.Value<string>(), out var recordingId))
                continue;
            string title = entry["recording_name"]?.Value<string>();
            // The same song recorded for several releases is listed once, under its best-known one.
            if (string.IsNullOrWhiteSpace(title) || !seen.Add(title.Trim()))
                continue;

            var artist = new MiniArtist { Id = artistMbid, Title = entry["artist_name"]?.Value<string>() };
            var track = new Track
            {
                Id = recordingId.ToString(),
                Title = title,
                PrimaryArtist = artist,
                AlbumArtist = artist,
                Artists = new List<MiniArtist> { artist },
                Duration = TimeSpan.FromMilliseconds(entry["length"]?.Value<long?>() ?? 0),
                Popularity = entry["total_listen_count"]?.Value<int?>() ?? 0,
                Updated = DateTime.Now,
            };
            if (Guid.TryParse(entry["release_mbid"]?.Value<string>(), out var releaseId))
                track.Album = new MiniAlbum { Id = releaseId, Title = entry["release_name"]?.Value<string>() };
            MusicBrainz.AddDefaultRights(ref track);
            tracks.Add(track);
            if (tracks.Count >= limit)
                break;
        }
        return tracks;
    }

    public static async Task<Dictionary<string, int>> GetRecordingPopularity(IEnumerable<string> recordingMbids)
    {
        var requestBody = new
        {
            recording_mbids = recordingMbids.ToList()
        };
        
        var httpResponse = await $"{API_URL}/1/popularity/recording"
            .WithHeader("User-Agent", "Zune/4.8")
            .PostJsonAsync(requestBody);
        
        var response = await httpResponse.GetJsonAsync<List<JObject>>();

        Dictionary<string, int> popularities = new();

        foreach (var entry in response)
        {
            var totalListenCount = entry["total_listen_count"]?.Value<int?>();
            if (totalListenCount is null)
                continue;
            
            var recordingMbid = entry["recording_mbid"]!.Value<string>();
            popularities[recordingMbid] = totalListenCount.Value;
        }

        return popularities;
    }
    
    public static async Task<Dictionary<string, int>> GetReleasePopularity(IEnumerable<string> releaseMbids)
    {
        var requestBody = new
        {
            release_mbids = releaseMbids.ToList()
        };
        
        var httpResponse = await $"{API_URL}/1/popularity/release"
            .WithHeader("User-Agent", "Zune/4.8")
            .PostJsonAsync(requestBody);
        
        var response = await httpResponse.GetJsonAsync<List<JObject>>();

        Dictionary<string, int> popularities = new();

        foreach (var entry in response)
        {
            var totalListenCount = entry["total_listen_count"]?.Value<int?>();
            if (totalListenCount is null)
                continue;
            
            var releaseMbid = entry["release_mbid"]!.Value<string>();
            popularities[releaseMbid] = totalListenCount.Value;
        }

        return popularities;
    }
}