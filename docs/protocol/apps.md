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
There are no pictures and no offers, so nothing can be downloaded. Windows Phone lists are
empty.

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
