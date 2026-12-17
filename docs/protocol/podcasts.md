# Podcasts (`SEID_Catalog`)

- Feed lookup (*confirmed*, seen in the nginx log): `GET {catalog}/v3.2/{locale}/podcast?url={feed address}`. The Zune 4.8 client
  does not escape the feed address, so an address with its own query string
  (`.../feed.aspx?xsl=2&web=/&page=...`) arrives split into several query parameters. The
  server takes everything after `url=` as the address (escaped addresses are unescaped).
- The server fetches the feed and passes the RSS through. A feed that doesn't answer within
  20 s gets 404, so Zune doesn't hang (old Microsoft feeds such as academymobile.microsoft.com
  no longer answer).
- Search: `GET {catalog}/v3.2/{locale}/podcast?q={text}`.

## Podcast marketplace pages

The client's data schemas for these pages are in `PODCASTDATA.SCHEMA.XML` inside
`ZuneMarketplaceResources.dll` (*from the binary*, read with `scripts/uib-schemas.py`, see
[catalog-schemas.md](catalog-schemas.md)). XPaths are matched without namespaces.

| Page part | Request (*confirmed* in the nginx log unless noted) | Result type | Mapped from |
| --- | --- | --- | --- |
| Front page features | `GET music/hub/podcast/` | `FeatureList` | `/feed/entry`, each `Feature`: `/title`, `/sortTitle`, `/content`, `/image/id`, `/link/target`, `/link/type` |
| Top podcasts | `GET podcastchart/zune/podcasts/?chunkSize=10` | `PodcastList` | `/feed/entry` |
| Category list | `GET podcastCategories/` | `PodcastCategoryList` | `/feed/entry` with `/id`, `/title` |
| One category (*from the binary*) | `GET podcastCategories/{id}` | `CategoryDetails` | `/feed/title`, `/feed/id`, sub-categories in `/feed/entry` |
| Podcasts in a category (*from the binary*) | `GET podcastCategories/{id}/podcasts` (+ `orderby`, `startsWith`, `type`, paging `count`/`startIndex`) | `PodcastList` | `/feed/entry` |
| A podcast collection | `GET podcastCollections/{id}` | `PodcastList` | `/feed/entry` |
| One podcast | `GET podcast/{id}/` (or `?url=`) | `PodcastInstance` | `/entry` |

A podcast (`PodcastSeries`) is read from `/id`, `/title`, `/image/id`, `/content`
(short and long description), `/isExplicit`, `/author/name`, `/contentType`, `/feedUrl`
(what Subscribe uses), `/websiteUrl`, `/dateAdded` and `/categories/category`
(`/id`, `/title`).

Feature link types the marketplace knows (string constants next to `LinkTypePodcast` and
friends in the same DLL): `album`, `artist`, `musicgenre`, `musicvideo`, `playlist`,
`track`, `features`, `podcast`, `hub`, `url`, `movie`, `movietrailer`, `videoshort`,
`featurecollection`, `musicvideocollection`, `albumcollection`, `podcastcollection`,
`application`, `chart`, `music`, `tvshow`, plus TV series/season/episode/network and
channel. The hub uses `podcast` with the podcast id as target (*guess* that the client
opens the podcast page from it; Mike to confirm).

The front page uses the hub's entries by position (*confirmed* in the nginx log): the first
is the featured podcast, and for each of the next four Zune asks
`podcastCollections/{link target}`, even when the link type is `podcast`. So the server sends
one `podcast` feature followed by four `podcastcollection` features whose target is a genre
id (true crime, comedy, news, technology); `podcastCollections/{genre}` answers that genre's
ten most popular podcasts. A podcast id there gets a list of just that podcast.

Before 2026-12-17 the hub answered 404 and the category list was a flat list of all 110
Taddy genres.

## Where the data comes from

- Hub and categories: Taddy's popularity ranking (`getPopularContent`, optionally
  `filterByGenres`). Category ids are Taddy genre names (`PODCASTSERIES_COMEDY`);
  sub-categories are the genres whose name extends the parent's.
- Top podcasts: ListenNotes best podcasts, with the feed address looked up on Taddy.
- `podcast/{id}` takes either id kind: Taddy first (no monthly quota), then ListenNotes.
  ListenNotes' free plan replaces the feed address with an upgrade note, so that is
  dropped and Taddy's address used.
- Podcast artwork is stored in the image table and sent as
  `http://image.catalog.zune.net/v3.2/{locale}/image/{id}`: the Zune PC can't load https
  images.

Server: `Zune.Net.Catalog/Controllers/Podcast/PodcastController.cs`, `ChartController.cs`.
