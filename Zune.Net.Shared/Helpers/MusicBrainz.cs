using MetaBrainz.MusicBrainz;
using Microsoft.AspNetCore.Hosting;
using OwlCore.Net.Http;
using System;
using System.Net.Http;
using Zune.Xml.Catalog;

namespace Zune.Net.Helpers
{
    public static partial class MusicBrainz
    {
        public static readonly Query _query = new("Zune", "4.8", "https://github.com/ZuneDev/ZuneNetApi");

        public static void Initialize(IWebHostEnvironment env)
        {
            // assume worst-case scenario, mix is getting hit at the same time as catalog. The
            // frontent cache, nginx, will serve up cached results, but this interleave of 1.5s
            // might be enought to avoid a race.
            Query.DelayBetweenRequests = 1.5;

            _query.ConfigureClientCreation(delegate
            {
                // might be useful to put this as a shared resource between mix and cog
                var cachePath = System.IO.Path.Combine(env.ContentRootPath, "bin", "cache");
                var cacheTime = TimeSpan.FromHours(1);
                return new HttpClient(new CachedHttpClientHandler(cachePath, cacheTime));
            });
        }

        public static void AddDefaultRights<T>(ref T media) where T : Media
        {
            media.Rights ??= new();
            // Zune's native catalog reader (ZuneService.dll) knows only these licenseRight
            // values for music: Preview, PreviewStream, Stream, Subscription, Purchase,
            // PurchaseStream, SubscriptionFree, AlbumPurchase, TransferToPortableDevice,
            // Rent, RentStream, SeasonPurchase and SeasonPurchaseStream. Any other value,
            // such as "Download", makes it throw away the whole rights list, so a preview
            // fails with 0xC00D0033 and the player hangs at "Opening". Songs and albums
            // therefore never get the Download right.
            if (media is not Track && media is not Album)
            {
                media.Rights.Add(new()
                {
                    MediaInstanceId = "3b871100-1000-11db-89ca-0019b92a3933",
                    ProviderCode = "117767492:MP3_DOWNLOAD_UENC_256kb_075",
                    Price = 0,
                    CurrencyCode = null,
                    LicenseType = "Download",
                    LicenseRight = MediaRightsEnum.Download,
                    AudioEncoding = AudioEncodingEnum.MP3,
                    OfferId = Guid.Parse("9534a201-2102-11db-89ca-0019b92a3933"),
                    FileSize = 500
                });
            }

            if (media is Album album)
                AddDefaultAlbumRights(ref album);
            else if (media is Track track)
                AddDefaultTrackRights(ref track);

            media.Actionable = true;
        }

        public static void AddDefaultAlbumRights(ref Album album)
        {
            // Albums are sold for the songs' price, capped like the old store. Offer and
            // instance ids are made from the album id (see MediaOffers), so the commerce
            // service knows what is being bought.
            int points = MediaOffers.AlbumPoints(album.Tracks?.Count ?? 0);
            album.Rights ??= new();
            album.Rights.Add(new()
            {
                MediaInstanceId = MediaOffers.Encode(album.Id, MediaOfferKind.AlbumInstance).ToString(),
                ProviderCode = "117767492:MP3_DOWNLOAD_UENC_256kb_075",
                Price = points,
                PointsPrice = points,
                DisplayPrice = points.ToString(),
                CurrencyCode = MediaOffers.PointsCurrency,
                LicenseType = "Download",
                LicenseRight = MediaRightsEnum.AlbumPurchase,
                AudioEncoding = AudioEncodingEnum.MP3,
                OfferId = MediaOffers.Encode(album.Id, MediaOfferKind.AlbumPurchase),
            });
            album.Actionable = true;
        }

        public static void AddDefaultTrackRights(ref Track track)
        {
            // The song's own purchase offer, priced in Microsoft Points. The Zune software reads
            // it from https://catalog-ssl.zune.net/v3.2/{locale}/music/track/{id} before the
            // purchase dialog, and sends offerId back to billing/purchaseasset.
            track.Rights ??= new();
            track.Rights.Add(new()
            {
                MediaInstanceId = MediaOffers.Encode(track.Id, MediaOfferKind.TrackInstance).ToString(),
                ProviderCode = "117767492:MP3_DOWNLOAD_UENC_256kb_075",
                Price = MediaOffers.TrackPoints,
                PointsPrice = MediaOffers.TrackPoints,
                DisplayPrice = MediaOffers.TrackPoints.ToString(),
                CurrencyCode = MediaOffers.PointsCurrency,
                LicenseType = "MP3 Purchase",
                LicenseRight = MediaRightsEnum.Purchase,
                AudioEncoding = AudioEncodingEnum.MP3,
                OfferId = MediaOffers.Encode(track.Id, MediaOfferKind.TrackPurchase),
            });
            // The preview. The Zune software plays it by sending this mediaInstanceId to
            // commerce asset/location (LicenseRight Preview), which answers with a URL. The id
            // carries the song's MusicBrainz id (MediaOffers), so commerce knows which song.
            // The shell only offers Preview for WMA, so the right says WMA even though the
            // audio served is MP3.
            track.Rights.Add(new()
            {
                MediaInstanceId = MediaOffers.Encode(track.Id, MediaOfferKind.TrackPreview).ToString(),
                ProviderCode = "117767492:MP3_DOWNLOAD_UENC_256kb_075",
                Price = 0,
                CurrencyCode = "MPT",
                LicenseType = "WMA Preview",
                LicenseRight = MediaRightsEnum.Preview,
                AudioEncoding = AudioEncodingEnum.WMA,
                OfferId = MediaOffers.Encode(track.Id, MediaOfferKind.TrackPreview),
            });
        }
    }
}
