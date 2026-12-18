using Atom.Xml;
using Microsoft.AspNetCore.Mvc;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Net.Mime;
using System.Text.Json;
using Flurl.Http;
using MetaBrainz.Common;
using MetaBrainz.MusicBrainz.Interfaces.Entities;
using System.Threading.Tasks;
using Zune.DB;
using Zune.Net.Features;
using Zune.Net.Helpers;
using Zune.Xml.Catalog;
using ListenBrainz = Zune.Net.Helpers.ListenBrainz;

namespace Zune.Net.Catalog.Controllers.Music
{
    [Route("/music/artist/")]
    [Produces(Atom.Constants.ATOM_MIMETYPE)]
    public class ArtistController(ZuneNetContext database, IdMapper idMapper) : Controller
    {
        [HttpGet, Route("")]
        public ActionResult<Feed<Artist>> Search()
        {
            if (!Request.Query.TryGetValue("q", out var queries) || queries.Count != 1)
                return BadRequest();

            return MusicBrainz.SearchArtists(queries[0], Request.Path);
        }

        [HttpGet, Route("{mbid}")]
        public async Task<ActionResult<Artist>> Details(Guid mbid)
        {
            var (version, culture) = this.GetCurrentVersionAndCulture();
            if (ZuneCatalogIds.IsLegacyMicrosoftId(mbid))
                return UnknownArtist(mbid);

            JObject dc_artist;
            IArtist mb_artist;
            try
            {
                (dc_artist, mb_artist) = await Discogs.GetDCArtistByMBID(mbid);
            }
            catch (Exception ex) when (IsLookupFailure(ex))
            {
                return UnknownArtist(mbid);
            }

            Artist artist = MusicBrainz.MBArtistToArtist(mb_artist);
            artist.Links.Add(new($"/v{version}/{culture}{Request.Path.Value}", relation: "self"));

            if (dc_artist != null)
            {
                var dcImageId = new Guid(dc_artist.Value<int>("id"), 0, 0, new byte[] { 0, 0, 0, 0, 0, 0, 0, 0 });
                artist.Images = new() { new() { Id = dcImageId } };

                artist.BiographyLink = $"/v{version}/{culture}{Request.Path.Value}biography";
                artist.Biography = dc_artist.Value<string>("profile");
                artist.Links.Add(new($"/v{version}/{culture}{Request.Path.Value}biography", relation: "zune://artist/biography"));

                var dc_artist_image = dc_artist.Value<JArray>("images")?.FirstOrDefault(i => i.Value<string>("type") == "primary");
                if (dc_artist_image != null)
                {
                    string artistImageUrl = dc_artist_image.Value<string>("uri");
                    await database.AddImageAsync(artistImageUrl);
                    artist.BackgroundImage = new() { Id = dcImageId };
                }
            }

            return artist;
        }

        /// <summary>
        /// Internal address (service name "catalog") of an artist's list picture, registered
        /// with image.catalog for artist tiles (see GenreController).
        /// </summary>
        public static string PictureUrl(string artistId, string name) =>
            $"http://catalog:8080/music/artist/{artistId}/picture?name={Uri.EscapeDataString(name)}";

        /// <summary>An artist's picture from Deezer, found by name; 404 when there is none.</summary>
        [HttpGet, Route("{mbid}/picture")]
        public async Task<IActionResult> Picture(Guid mbid, [FromQuery] string name)
        {
            string url = await Deezer.FindArtistPictureUrl(name);
            if (url == null)
                return NotFound();
            try
            {
                return File(await url.GetBytesAsync(), "image/jpeg");
            }
            catch (FlurlHttpException)
            {
                return NotFound();
            }
        }

        [HttpGet, Route("{mbid}/tracks")]
        public async Task<ActionResult<Feed<Track>>> Tracks(Guid mbid,
            [FromQuery] int? chunkSize = null, [FromQuery(Name = "orderby")] string orderBy = null)
        {
            if (ZuneCatalogIds.IsLegacyMicrosoftId(mbid))
                return EmptyFeed<Track>(mbid, "tracks");

            Feed<Track> feed = EmptyFeed<Track>(mbid, "tracks");
            orderBy = orderBy?.ToLowerInvariant();

            // Top songs ("top songs" on the artist page): ListenBrainz's most listened
            // recordings, already ranked. Falls back to MusicBrainz below.
            if (orderBy is "mostplayed" or "playrank")
            {
                try
                {
                    feed.Entries = await ListenBrainz.GetTopRecordingsForArtist(mbid, chunkSize ?? 20);
                    if (feed.Entries.Count > 0)
                        return feed;
                }
                catch (Exception ex) when (IsLookupFailure(ex))
                {
                }
            }

            try
            {
                feed.Entries = await MusicBrainz.GetArtistTracksByMBID(mbid, chunkSize)
                    .Take(chunkSize ?? 20)
                    .ToListAsync();
            }
            catch (Exception ex) when (IsLookupFailure(ex))
            {
                return DontCache(feed);
            }

            if (orderBy is "mostplayed" or "playrank")
            {
                // We need data from ListenBrainz to sort this
                var trackMbids = feed.Entries.Select(track => track.Id).ToList();
                var popularities = await TryGetPopularity(() => ListenBrainz.GetRecordingPopularity(trackMbids));

                foreach (var track in feed.Entries)
                    if (popularities.TryGetValue(track.Id, out var popularity))
                        track.Popularity = popularity;
            }
            
            var cultureFeature = HttpContext.Features.Get<ICultureFeature>();
            var culture = cultureFeature?.GetCultureInfo() ?? CultureInfo.CurrentCulture;

            Comparison<Track> sortComparer = orderBy switch
            {
                "title" => (a, b) => culture.CompareInfo.Compare(a.SortTitle ?? a.Title.Value, b.SortTitle ?? b.Title.Value),
                "mostplayed" or
                "playrank" or
                _ => (a, b) => b.Popularity.CompareTo(a.Popularity),
            };

            feed.Entries.Sort(sortComparer);
            return feed;
        }

        [HttpGet, Route("{mbid}/albums")]
        [HttpGet, Route("{mbid}/relatedAlbums")]
        public async Task<ActionResult<Feed<Album>>> Albums(Guid mbid,
            [FromQuery] int? chunkSize = null, [FromQuery(Name = "orderby")] string orderBy = null)
        {
            if (ZuneCatalogIds.IsLegacyMicrosoftId(mbid))
                return EmptyFeed<Album>(mbid, "albums");

            Feed<Album> feed = EmptyFeed<Album>(mbid, "albums");
            try
            {
                feed.Entries = (await MusicBrainz.GetArtistAlbumGroupsAsync(mbid))
                    .Take(chunkSize ?? 100)
                    .ToList();
            }
            catch (Exception ex) when (IsLookupFailure(ex))
            {
                return DontCache(feed);
            }
            
            orderBy = orderBy?.ToLowerInvariant();
            if (orderBy is "mostplayed" or "playrank")
            {
                // We need data from ListenBrainz to sort this
                var releaseMbids = feed.Entries.Select(album => album.Id).ToList();
                var popularities = await TryGetPopularity(() => ListenBrainz.GetReleasePopularity(releaseMbids));

                foreach (var album in feed.Entries)
                    if (popularities.TryGetValue(album.Id, out var popularity))
                        album.Popularity = popularity;
            }
            
            var cultureFeature = HttpContext.Features.Get<ICultureFeature>();
            var culture = cultureFeature?.GetCultureInfo() ?? CultureInfo.CurrentCulture;

            Comparison<Album> sortComparer = orderBy?.ToLowerInvariant() switch
            {
                "title" => (a, b) => culture.CompareInfo.Compare(a.SortTitle ?? a.Title.Value, b.SortTitle ?? b.Title.Value),
                "mostplayed" or
                "playrank" => (a, b) => b.Popularity.CompareTo(a.Popularity),
                "releasedate" or
                _ => (a, b) => b.ReleaseDate.CompareTo(a.ReleaseDate)
            };

            feed.Entries.Sort(sortComparer);
            return feed;
        }

 	    [HttpGet, Route("{mbid:guid}/deviceBackgroundImage")]
        [HttpGet, Route("{mbid:guid}/primaryImage")]
        public async Task<IActionResult> PrimaryImage(Guid mbid,
            [FromQuery] bool resize = false, [FromQuery(Name = "width")] int? requestedWidth = null,
            [FromQuery] string contentType = MediaTypeNames.Image.Jpeg)
        {
            if (ZuneCatalogIds.IsLegacyMicrosoftId(mbid))
                return NotFound();

            var dcArtist = await Discogs.GetDCArtistByMBID(mbid, idMapper);
            var imgUrl = dcArtist?["images"]?
                .FirstOrDefault(i => i.Value<string>("type") == "primary")?
                .Value<string>("uri");

            return await this.GetAndResizeImageAsync(imgUrl, resize, requestedWidth, contentType);
        }

        [HttpGet, Route("{mbid}/biography")]
        public async Task<ActionResult<Entry>> Biography(Guid mbid)
        {
            var entry = new Entry
            {
                Id = $"tag:catalog.zune.net,1900-01-01:/music/artist/{mbid}/biography",
                Title = "",
                Links = { new(Request.Path) },
                Content = "",
                Updated = DateTime.Now,
            };
            if (ZuneCatalogIds.IsLegacyMicrosoftId(mbid))
                return entry;

            try
            {
                (var dc_artist, var mb_artist) = await Discogs.GetDCArtistByMBID(mbid);
                entry.Title = mb_artist.Name;
                var profile = dc_artist?.Value<string>("profile");
                if (!string.IsNullOrEmpty(profile))
                    entry.Content = Discogs.DCProfileToBiographyContent(profile);
            }
            catch (Exception ex) when (IsLookupFailure(ex)) { }

            return entry;
        }

        [HttpGet, Route("{mbid}/images")]
        public async Task<ActionResult<Feed<Image>>> Images(Guid mbid)
        {
            Feed<Image> feed = new()
            {
                Id = $"tag:catalog.zune.net,1900-01-01:/music/artist/{mbid}/images",
                Title = "images",
                Links = { new(Request.Path) },
                Updated = DateTime.Now,
            };
            if (ZuneCatalogIds.IsLegacyMicrosoftId(mbid))
                return feed;

            JObject dc_artist;
            try
            {
                IArtist mb_artist;
                (dc_artist, mb_artist) = await Discogs.GetDCArtistByMBID(mbid);
                feed.Title = mb_artist.Name;
            }
            catch (Exception ex) when (IsLookupFailure(ex))
            {
                return feed;
            }
            if (dc_artist == null)
                return feed;

            int dcid = dc_artist.Value<int>("id");
            byte[] zero = new byte[] { 0, 0, 0, 0, 0, 0, 0, 0 };

            var images = dc_artist.Value<JToken>("images");
            if (images != null)
            {
                feed.Entries = images.Select((j, idx) => 
                {
                    // Encode DCID and image index in ID
                    Guid imgId = new(dcid, (short)idx, 0, zero);

                    return new Image
                    {
                        Id = imgId,
                        Instances = new()
                        {
                            new()
                            {
                                Id = imgId,
                                // The Zune PC software crashes on https image URLs, and Discogs
                                // only serves https: point at our image service, which decodes
                                // the Discogs id and image index from this id.
                                Url = $"http://image.catalog.zune.net/v3.2/en-US/image/{imgId}",
                                Format = "jpg",
                                Width = j.Value<int>("width"),
                                Height = j.Value<int>("height"),
                            }
                        }
                    };
                }).ToList();
            }

            return feed;
        }

        [HttpGet, Route("{mbid}/similarArtists")]
        public async Task<ActionResult<Feed<Artist>>> SimilarArtists(Guid mbid)
        {
            if (ZuneCatalogIds.IsLegacyMicrosoftId(mbid))
                return EmptyFeed<Artist>(mbid, "Similar");

            var relatedArtists = await LastFM.GetSimilarArtist(mbid);
            var feed = LastFM.CreateFeed<Artist>(Request.Path.Value, "Similar");
            IdMapper mapped = new IdMapper();
            List<Guid> mbidList = [];

            foreach (var artist in relatedArtists)
            {
                if(artist.Id != null)
                    mbidList.Add(new Guid(artist.Id));
            }

            var artistIdList = await mapped.BatchGetArtistIdsAsync(mbidList, WikidataProperty.MBArtistId).ToListAsync();

            foreach (var artist in relatedArtists)
            {                
                foreach (var artistId in artistIdList)
                {
                    if(artist.Id != null && artistId.Discogs != null)
                    {
                        if(artistId.MusicBrainz == new Guid(artist.Id))
                            artist.Images = new() { new() { Id = new Guid(int.Parse(artistId.Discogs), 0, 0, new byte[] { 0, 0, 0, 0, 0, 0, 0, 0 }) } }; 
                    }
                }

                feed.Entries.Add(artist);
            }

            return feed;
        }
            // Sub-feeds of the artist page that this server has no source for yet. The Zune
        // software asks for each one when an artist is opened and treats an error as a
        // broken page, so they answer with an empty Atom feed.
        [HttpGet, Route("{id}/events")]
        public ActionResult<Feed<Entry>> Events(string id) => EmptyFeed<Entry>(id, "events");

        [HttpGet, Route("{id}/influencers")]
        public ActionResult<Feed<Artist>> Influencers(string id) => EmptyFeed<Artist>(id, "influencers");

        [HttpGet, Route("{id}/playlists")]
        public ActionResult<Feed<Entry>> Playlists(string id) => EmptyFeed<Entry>(id, "playlists");

        [HttpGet, Route("{id}/musicVideos")]
        [HttpGet, Route("{id}/videos")]
        public ActionResult<Feed<Entry>> MusicVideos(string id) => EmptyFeed<Entry>(id, "musicVideos");

        [HttpGet, Route("{id}/appearsOnAlbums")]
        public ActionResult<Feed<Album>> AppearsOnAlbums(string id) => EmptyFeed<Album>(id, "appearsOnAlbums");

        /// <summary>
        /// For an empty answer because MusicBrainz was busy or down: the nginx cache in front
        /// keeps good catalog answers for 7 days and ignores Cache-Control, but honors
        /// X-Accel-Expires, so the next visit asks again instead of getting the empty list.
        /// </summary>
        private Feed<T> DontCache<T>(Feed<T> feed) where T : class
        {
            Response.Headers["X-Accel-Expires"] = "0";
            return feed;
        }

        private Feed<T> EmptyFeed<T>(object id, string title) where T : class => new()
        {
            Id = id.ToString(),
            Title = title,
            Links = { new Link(Request.Path) },
            Updated = DateTime.Now,
        };

        // An artist entry with nothing but its id, for ids MusicBrainz doesn't know (such as
        // Microsoft's old catalog ids from the user's collection). The Zune software then
        // shows the artist from its own collection data without marketplace extras.
        private Artist UnknownArtist(Guid id)
        {
            var (version, culture) = this.GetCurrentVersionAndCulture();
            return new Artist
            {
                Id = id.ToString(),
                Title = "",
                Updated = DateTime.Now,
                Links = { new($"/v{version}/{culture}{Request.Path.Value}", relation: "self") },
            };
        }

        // MusicBrainz answers an unknown id with 404 (HttpError), and sometimes with an
        // error body that its JSON reader can't parse (JsonException). Discogs and the
        // network can fail too. None of these should become a 500 on the artist page.
        private static bool IsLookupFailure(Exception ex) =>
            ex is HttpError or JsonException or HttpRequestException or FlurlHttpException
               or TaskCanceledException or NullReferenceException;

        private static async Task<Dictionary<TKey, T>> TryGetPopularity<TKey, T>(Func<Task<Dictionary<TKey, T>>> get)
        {
            try { return await get(); }
            catch (Exception ex) when (IsLookupFailure(ex)) { return new(); }
        }
    }
}
