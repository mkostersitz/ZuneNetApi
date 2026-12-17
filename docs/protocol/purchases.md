# Buying songs and albums

How the Zune PC software (4.8) buys music, and what ZuneNetApi answers. Purchases are
simulated: Microsoft Points come off the account's balance (see `billing/purchasepointsbundle`
for adding points) and the purchase is recorded for purchase history. No money moves and no
audio file or license is delivered yet.

## Flow

1. **Price lookup (GetOffers).** When the purchase dialog opens, `ZuneService.dll` fetches
   each selected song or album from the catalog over HTTPS, with the sign-in ticket
   (`Authorization: WLID1.0 ...`):

       GET https://catalog-ssl.zune.net/v3.2/{locale}/music/track/{id}
       GET https://catalog-ssl.zune.net/v3.2/{locale}/music/album/{id}

   `catalog-ssl.zune.net` is endpoint 17 in the client's built-in endpoint table (16 is the
   plain `catalog.zune.net/v3.2`). If the name doesn't resolve, the dialog stays empty and
   says "Can't purchase due to a network error" (C00D129F, original error 801901F6 =
   HTTP 502, which is what a proxy returns for a name it can't look up).

   From each entry the client reads `rights/right` with `licenseRight`, `licenseType`,
   `offerId`, `mediaInstanceId`, `price`, `displayPrice`, `priceCurrencyCode`,
   `audioEncoding` and `clientTypes/clientType`. A song is bought through its right with
   `licenseRight` = `Purchase`, an album through `AlbumPurchase`. Prices are in points
   (`priceCurrencyCode` = `MPT`).

2. **Balance.** `POST commerce.zune.net/{locale}/account/balances` and
   `billing/enumeratepointsbundles`. If the total is more than the balance, the dialog
   offers the smallest points bundle that covers it instead of buying.

2b. **Past purchases.** `POST commerce.zune.net/{locale}/billing/verifypastpurchase`
   (form-encoded content type, XML body) with `AcquisitionInfoRequest` /
   `AcquisitionInfoInputs` / `AcquisitionInfoInput` / `InstanceID` = the Purchase right's
   `mediaInstanceId`. The client reads `AcquisitionInfoResponse/AcquisitionInfoOutputs/AcquisitionInfoOutput`.
   If this call fails, the dialog says "None of the selected items is available for
   purchase". ZuneNetApi lists only the songs the account already owns (InstanceID, OfferID,
   LicenseRight, IsDownloadable). The field names are a guess from the client's strings.

3. **Purchase.** `POST https://commerce.zune.net/{locale}/billing/purchaseasset`:

   ```xml
   <PurchaseRequest xmlns="http://schemas.zune.net/commerce/2009/01"
                    xmlns:usg="http://schemas.zune.net/usage/2008/09">
     <Offers>
       <Offer>
         <ExpectedPrice><Amount>79.00</Amount><Currency>...</Currency></ExpectedPrice>
         <OfferID>{offerId from the catalog right}</OfferID>
       </Offer>
     </Offers>
     <PaymentInfo>
       <PaymentInstrumentID/><PaymentType>Points</PaymentType><Token/>
     </PaymentInfo>
   </PurchaseRequest>
   ```

   The client looks for a `PurchaseResponse` root; errors are read from
   `PurchaseResponse/Error/ErrorCode` and `Description`. (The exact success body Microsoft
   sent is not known; the root element name is from `ZuneService.dll`.)

4. **Download and license** (songs: see [music-downloads.md](music-downloads.md)). After a successful purchase the client
   queues downloads: `asset/location` (`LocationRequest` with `LocationInput`:
   `InstanceID`, `LicenseRight`, `LogToDownloadHistory`) answered by
   `LocationResponse/LocationOutputs/LocationOutput` (`DownloadUrl`,
   `DownloadAcknowledgementUrl`, `IsDownloadable`, `IsLicenseAvailable`), then
   `asset/acquirelicense` (`LicenseRequest`) for DRM-protected WMA and
   `asset/acklicensedelivery`. MP3 purchases need no license.

5. **History.** `POST commerce.zune.net/v2/{locale}/billing/purchaseHistory?tunerType=zunePCClient&mediaTypeOrCategory=Track&startIndex=1&chunkSize=50`
   returns an Atom feed. Each song entry holds the catalog track fields (`title`, `id`,
   `primaryArtist/id`, `primaryArtist/name`, `album/id`, `album/title`, `trackNumber`,
   `length`) plus `purchaseDate` and `mediaInstances/mediaInstance` with `isDownloadable`
   and `licenseRight`. With `isDownloadable` true the app offers to download the song again
   instead of buying it again. Other `mediaTypeOrCategory` values (Video, Movie, ...) come
   back empty.

## What ZuneNetApi does

- **Offer ids.** The catalog makes each song's and album's `offerId` and `mediaInstanceId`
  from its MusicBrainz id (`Zune.Xml/Catalog/MediaOffers.cs`): the id is mixed with a fixed
  salt and the GUID version nibble is replaced by the kind (1 song offer, 2 album offer,
  3 song instance, 4 album instance). Commerce decodes the offer id back to the MusicBrainz
  id, so the two services need no shared table.
- **Prices.** A song costs 79 points. An album costs 79 points per song, at most 800.
- **Purchase.** `billing/purchaseasset` looks the song or album up on MusicBrainz for its
  names, takes the points off the balance and stores one record per song in the account
  (`Member.MediaPurchases`). A song bought before is not charged again; an album with some
  songs already owned costs only the remaining songs (up to the album price).
- **History.** `mediaTypeOrCategory=Track` lists those songs, newest first. Points bundles
  are listed only when no type (or `PointsBundle`) is asked for.

## Setup notes

- The PC's hosts file must send `catalog-ssl.zune.net` to the server, like the other
  zune.net names. The server's HTTPS certificate must cover it (`*.zune.net` does).
- Behind nginx, Traefik receives `catalog-ssl.zune.net` over plain HTTP, so it needs a
  router for that host on the `web` entry point.
