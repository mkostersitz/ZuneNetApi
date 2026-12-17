# Videos and TV (`SEID_Catalog`)

The Videos tab's pages read the data schemas in `VIDEODATA.SCHEMA.XML` inside
`ZuneMarketplaceResources.dll` (*from the binary*, dump with `scripts/uib-schemas.py`, see
[catalog-schemas.md](catalog-schemas.md)). XPaths are matched without namespaces. Every
query adds `clientType=PC/Windows`.

Microsoft's video store is gone and nothing here can be bought, rented or played. The
server fills the pages with TV metadata from [TVMaze](https://www.tvmaze.com/api) (free, no
key, CC BY-SA) so they can be browsed.

## Requests

| Page part | Request | Result type | Server |
| --- | --- | --- | --- |
| Videos home (*confirmed*: 404 in the nginx log before 2026-12-17) | `GET music/hub/video` | `FeatureList` | three `featurecollection` entries: featured, new episodes, new series |
| A Videos home section (*confirmed*: Zune asks this for each hub entry's `/link/target`, whatever its link type) | `GET music/collection/features/{id}` | `FeatureList` | each section is one page of the home page's rotator (a large tile and four small ones, from a screenshot of the original store), so five features each, with landscape pictures (TVMaze background or banner, else episode still or poster): featured (top shows), new episodes (today's, link type `episode`), new movies (TMDB now playing, link type `movie`, poster pictures; the strip under the rotator; falls back to TV premieres without a TMDB key) |
| Top movies, the "top purchases" list (*confirmed* request) | `GET chart/zuneDownload/movie` (`chunkSize`), `chart/zuneRental/movie` | `ChartMovieList` (`/feed/entry/movie`: each entry wraps the movie in a `movie` element) | TMDB popular / top rated |
| TV home features | `GET music/hub/tvShow` | `FeatureList` | same sections as the video hub |
| Movie and trailer hubs (*confirmed*: Zune then asks `music/collection/features/{target}` for each entry, as on the Videos hub) | `GET music/hub/movie`, `music/hub/movieTrailer` | `FeatureList` | `featurecollection` entries: movies `movie-featured` (trending, rotator, wide pictures), `movie-new` (now playing), `movie-coming` (upcoming); trailers `trailer-featured`, `trailer-new` (upcoming) |
| Music video hub | `GET music/hub/musicVideo` | `FeatureList` | empty feed |
| All movies, movie search (*confirmed* search request) | `GET movie` (`orderby`, `chunkSize`), `GET movie?q=` (escaped twice) | `MovieList` (`/feed/entry`) | popular, or now playing for `orderby=releaseDate`; search |
| Movie page | `GET movie/{id}`, `movieTrailer/{id}` | `MovieDetails` (`/entry`): `id`, `title`, `sortTitle`, `content`, `releaseDate`, `rating`, `productionCompany`, `duration`, `image/id`, `contributors/contributor` (`name`, `roleId`, `roleName`), `genres/genre` (`id`, `title`) | US certification, runtime, director and top cast |
| Movie genres (*confirmed* request) | `GET movieGenre` | `MovieGenreList` (`id`, `title`) | TMDB genres; movies per genre at `movieGenre/{id}/movie` (*guess*) |
| Studios (*confirmed* request) | `GET movie/studio`, `movie/studio/{id}` (`StudioDetails`, `/entry`) | `MovieStudioList` | a fixed list of major studios; movies at `movie/studio/{id}/movie` (*guess*) |
| Trailers | `GET movieTrailer` | `MovieTrailerList` | upcoming movies (no trailer videos) |
| Top series | `GET tv/chart/zune/series` (`chunkSize`) | `SeriesList` | today's shows by TVMaze weight |
| Top episodes | `GET tv/chart/zune/episodes` (`chunkSize`) | `EpisodeList` | one of today's episodes per show, same order |
| Networks | `GET tv/network` | `NetworkList` | networks and streaming services of today's shows |
| One network | `GET tv/network/{id}` | `NetworkDetails` (`/entry/title`, `/entry/id`, `/entry/image/id`) | |
| A network's series / episodes | `GET tv/network/{id}/series`, `.../episode` (+ `orderby`, `startsWith`, paging) | `SeriesList` / `EpisodeList` | today's shows on that network |
| Categories | `GET tv/category` | `VideoCategoryList` | TVMaze's genres |
| A category's series / episodes | `GET tv/category/{id}/series`, `.../episode` | `SeriesList` / `EpisodeList` | today's shows in that genre |
| Series page | `GET tv/series/{id}` | `SeriesDetails`: the series in `/feed` (`title`, `id`, `sortTitle`, `releaseDate`, `content`, `rating`, `network`, `categories/category`, `image/id`, `backgroundImage/id`), seasons in `/feed/entry` | show with its seasons |
| A season's episodes | `GET tv/series/{id}/seasons/{season id}/episodes` | `EpisodeList` | season id is the season's `/id`, its number |
| Episode page | `GET tv/episode/{id}` | `EpisodeDetails`: `/entry`, `/entry/series`, `/entry/season`, `/entry/season/number` | |
| TV search | `GET tv/series?q=` | `SeriesList` | TVMaze show search |
| Specials (*confirmed*: `tv/short`, `tv/short?orderby=salesRank`) | `GET tv/short` (`orderby`, `q`), `tv/chart/zune/shorts`; page `tv/short/{id}` (`ShortDetails`, `/entry`: `length`, `productionCompany`, `image/id`, `backgroundImage/id`) | `ShortList` | stand-up comedy specials from TMDB (keyword 9716), movie ids |

Fields the client reads (`/` is the entry):

- **Series:** `id`, `title`, `sortTitle`, `content`, `productionCompany`, `image/id`,
  `releaseDate`, `rating`, `seasonCount`, `network` (`id`, `title`),
  `categories/category` (`id`, `title`), `salesRank`.
- **Episode:** the series fields that apply, plus `copyright`, `length` (xs:duration),
  `rights`, `episodeNumber`, `seasonNumber`, `series` (`id`, `title`).
- **Season:** `id` (an integer, also used as the title), `releaseDate`, `episodeCount`,
  `content`, `rating`, `image/id`, `rights`, `isComplete`.

Movies come from TMDB (`Zune.Net.Shared/Helpers/Tmdb.cs`, key `Constants.TMDB_API_KEY`, ids `544d4442-{kind:x4}-4000-8000-{id:x12}`, kind 1 movie, 2 company). Without a key the movie lists are empty.

Not yet handled:
`media/{id}` (`TypeOfMedia`).

## Ids and images

Zune wants GUID ids; TVMaze ids are numbers. They're wrapped as
`54564d5a-{kind}-4000-8000-{id}` (hex; kind 1 show, 2 episode, 3 network, 4 streaming
service). Pictures are stored in the image table and sent as `image/id`, so the client loads
them over http from `image.catalog.zune.net`.

## Limits

TVMaze has no popularity chart or per-network/per-genre lists, so charts, networks and
categories come from today's US broadcast and streaming schedules (refreshed every 3 hours).
A network or category with nothing airing today is empty. Series, seasons and episodes
work for any show (search finds them).

Server: `Zune.Net.Catalog/Controllers/Video/TvController.cs`,
`Zune.Net.Shared/Helpers/TvMaze.cs`.
