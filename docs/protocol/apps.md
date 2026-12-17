# Apps (`SEID_Catalog`)

The Apps tab's data schemas are in `MARKETPLACEDATA.SCHEMA.XML` inside
`ZuneMarketplaceResources.dll` (*from the binary*, dump with `scripts/uib-schemas.py`, see
[catalog-schemas.md](catalog-schemas.md)). The app queries default to `store=Zest`; Zune HD
app details add `clientType=All&version=latest`, Windows Phone queries
`clientType=WinMobile 7.1`.

The server lists the 62 games and apps Microsoft released for the Zune HD
(`Zune.Net.Catalog/Resources/zunehd-apps.json`, taken from Wikipedia's
[List of Zune applications](https://en.wikipedia.org/wiki/List_of_Zune_applications),
CC BY-SA: title, developer, genre, release date, version, and a description for apps).
Pictures are the apps' own icons: every `.zcp` holds one uncompressed square PNG or JPEG
(mostly 240x240, a few 160, 128, 120, 96 or 64 pixels). The catalog cuts it out and serves
it at `apps/{id}/icon`, registers `http://catalog:8080/apps/{id}/icon` (the container
network name) in the image table, and puts that image id in `image/id` of lists, hub items
and the app page, and in the app page's `screenshots/screenshot/id`. Windows Phone lists
are empty.

Each title's `package` field names its original `.zcp` package (`Title_version.zcp`, the
`version` field is the package's). An app whose package is in the catalog's packages folder
can be downloaded, see [Downloads](#downloads).

## Requests

| Page part | Request | Result type | Server |
| --- | --- | --- | --- |
| Apps home (*confirmed*: 404 in the nginx log before 2026-12-17) | `GET music/hub/game` | `EditorialLists`: `/feed/entry`, each with `/editorialItems/editorialItem` (feature fields: `title`, `sortTitle`, `content`, `link/target`, `link/type`, `image/id`) and its own `/link` | three lists: new, classic games, apps; items link type `application` |
| Windows Phone home | `GET clientTypes/WinMobile 7.1/hubTypes/apps/hub` | `EditorialLists` | empty |
| Categories | `GET appCategories` | `AppGenresResult` (`/feed/entry`: `id`, `title`) | `apps.games` plus the app genres (`apps.utilities`, ...) |
| Game genres | `GET appCategories/apps.games` | `AppGenresResult` | `apps.games.action`, `.board`, `.card`, `.music`, `.puzzle`, `.racing`, `.sports` |
| Apps in a category | `GET appCategories/{id}/apps` (+ `orderby`) | `ZuneHDAppsResult` | |
| All apps / search | `GET apps` (+ `orderby`, `cost`, `tag`) / `GET apps?q=` | `ZuneHDAppsResult` / `SearchAppsData` | search matches title, developer, genre |
| App page | `GET apps/{id}` | `ZuneHDAppData`: the app in `/feed` (`id`, `title`, `sortTitle`, `releaseDate`, `categories/category` with `name` for Zune HD and `title` for the others, `developer`, `publisher`, `copyright`, `content`, `shortDescription`, `screenshots/screenshot`, `offers`), `/feed/entry/version`, `/feed/entry/deviceCapabilities` | |
| Reviews | `GET apps/{id}/reviews` | `ReviewList` | empty |

An app in a list (`ZuneHDApp`): `id`, `title`, `sortTitle`, `image/id`, `releaseDate`,
`categories/category/name`, `version`, `developer`, `publisher`, `shortDescription`,
`offers`.

Exact URL shapes for the category and app queries are *guesses* from the schema (resource
type + id + representation); check the nginx log when a page stays empty.

App ids are stable GUIDs made from the title (MD5 of `zunehd-app:{title}`, version 4 bits).

Server: `Zune.Net.Catalog/Controllers/Apps/AppsController.cs`.

## Downloads

How an app gets from the marketplace onto a Zune HD (*from the binary*: `ZuneShell.dll`
`ZuneXml.App`, `ZuneUI.MarketplaceAppActionCommand`, `ZuneUI.Purchase`; strings in
`ZuneService.dll`; the exact request order is a *guess* until checked in the nginx log):

1. **Offer.** App lists and the app page carry `offers/offer` (app page: `/feed/offers/offer`),
   read with the song right fields: `licenseRight`, `offerId`, `mediaInstanceId`, `price`,
   `displayPrice`, `priceCurrencyCode`, `clientTypes/clientType`. The app page shows
   **Download** when there is a `Purchase` offer whose client type is `Zune 3.0` (the
   client's name for Zune devices; `WinMobile 7.0`/`7.1` are Windows Phone, whose buttons
   need a currency price). The server sends one free offer: price `0`, `MPT`, display
   price `Free`. All Zune HD apps were free.
2. **Purchase.** The purchase dialog gets the offers again (`ZuneService.dll` reads
   `feed/offers/offer`, `feed/entry/version` and `feed/entry/url` of the app, probably from
   `catalog-ssl` `apps/{id}`), asks `billing/verifypastpurchase` and buys through
   `billing/purchaseasset` like a song ([purchases.md](purchases.md)). App offers cost
   nothing and are not recorded, so an app can be downloaded again any time.
3. **Download.** `asset/location` with the offer's `mediaInstanceId` returns
   `DownloadUrl` = `http://catalog.zune.net/v3.2/en-US/apps/{id}/package.zcp`. The catalog
   serves the file as `application/x-ms-zcp` (the MIME type `ZuneService.dll` maps to
   `.zcp`). The app page's `/feed/entry/url` holds the same address. The Zune software saves
   the package in its applications folder (`ApplicationsDownloadFolder`) and syncs it to
   the Zune HD.

Offer and instance ids encode the app id like song ids do (`MediaOffers` kinds 6 =
`AppPurchase`, 7 = `AppInstance`), so commerce needs no app table.

### Packages folder

The catalog container reads the packages from `/data/zunehd-apps` (environment variable
`ZUNEHD_APPS_DIR`). `docker-compose.yml` mounts `${ZUNEHD_APPS_HOST_DIR:-./zunehd-apps}`
there read-only. Copy the 62 `.zcp` files into that folder with the names in
`zunehd-apps.json`; apps without a package stay browse-only. Keep nginx from caching the
packages (`proxy_cache off` for `/apps/{id}/package.zcp`), and after deploying, purge cached
`apps` pages so the new offers show.
