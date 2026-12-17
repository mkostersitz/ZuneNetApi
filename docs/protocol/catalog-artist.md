# Opening an artist

What the Zune PC software (4.8) asks `catalog.zune.net` and `image.catalog.zune.net` for
when an artist is opened, and what ZuneNetApi answers. Seen in a traffic capture on
2026-12-16 and in the server's nginx log.

## Two kinds of artist ids

The same artist page is reached two ways, and they use different ids and API versions.

| Opened from | Version | Id |
| --- | --- | --- |
| Marketplace (search, charts, an album) | `/v3.2/` | The id this server handed out: a MusicBrainz id, a random (version 4) GUID |
| The user's collection | `/v3.0/` | The id Microsoft's marketplace wrote into the file's tags years ago |

Microsoft's ids are time-based (version 1) GUIDs. Almost all of them end in
`-11db-89ca-0019b92a3933` (`xxxxxxxx-0200-...` or `xxxxxxxx-0600-...`); a few have other
time and node parts, such as `-11dc-9403-0019b9b20868`. Nothing public maps them to
MusicBrainz: Wikidata has no Zune, Xbox Music or Groove artist id property (checked
2026-12-16), and the old service that knew them is gone.

`ZuneCatalogIds.IsLegacyMicrosoftId` tells them apart by the GUID version nibble. For a
Microsoft id the catalog does not ask MusicBrainz (which only answers 404, or an error body
its JSON reader rejects with "Expected property 'id' not found") and answers with empty data
instead. The client then shows the artist from its own collection data.

## Requests from the collection (v3.0)

    GET /v3.0/{locale}/music/artist/{id}
    GET /v3.0/{locale}/music/artist/{id}/biography
    GET /v3.0/{locale}/music/artist/{id}/albums?orderby=ReleaseDate
    GET /v3.0/{locale}/music/artist/{id}/tracks?orderby=PlayRank&chunkSize=10
    GET /v3.0/{locale}/music/artist/{id}/images?chunkSize=10
    GET /v3.0/{locale}/music/artist/{id}/similarArtists?chunkSize=10
    GET image.catalog.zune.net/v3.0/{locale}/music/artist/{id}/deviceBackgroundImage?width=480&resize=true&contenttype=image/jpeg

For a Microsoft id the answers are an artist entry with only `id`, an empty `title` and a
`self` link; a biography entry with empty content; and empty Atom feeds for albums, tracks,
images and similar artists. `deviceBackgroundImage` answers 404 (no picture) for these ids.
For a MusicBrainz id it is the artist's Discogs primary image, the same as `primaryImage`.
Before this change every one of these returned 500 except `similarArtists`.

## Requests from the marketplace (v3.2)

Besides the artist, `albums`, `relatedAlbums`, `tracks` and `similarArtists` (which have
data), the artist page asks for:

    GET /v3.2/{locale}/music/artist/{id}/events/
    GET /v3.2/{locale}/music/artist/{id}/influencers/
    GET /v3.2/{locale}/music/artist/{id}/playlists/?chunkSize=100&orderby=CreatedDate
    GET /v3.2/{locale}/music/artist/{id}/musicVideos/?clientType=PC/Windows&chunkSize=10&orderby=ReleaseDate
    GET /v3.2/{locale}/music/artist/{id}/appearsOnAlbums/?isActionable=True&orderby=ReleaseDate

Note the trailing slash. The server has no source for these yet and answers each with an
empty Atom feed (`<a:feed>` with `id`, `title`, `updated` and a `self` link). Top listeners
(`socialapi.zune.net/.../music/artist/{id}/toplisteners`) is answered by the social
service, also empty.

The album page asks for:

    GET /v3.2/{locale}/music/album/{id}/review/

The review comes from AllMusic when Wikidata maps the album to an AllMusic id. When it
doesn't, or AllMusic fails, the answer is an album entry without a `review` element
(it used to be 400 or 404).

## Picking an artist by typing (Picks tab, search box)

The artist box on the Picks tab (Smart DJ) and the search box send every keystroke as a
prefix search to the catalog root (ZuneShell `CatalogPrefixSearchQueryHelper`):

    GET /v3.2/{locale}/?prefix=Kis&includeZuneRadioArtists=true&clientType=PC/Windows

The search box sends `includeTracks`, `includeAlbums`, `includeArtists` (and video, TV,
podcast and app flags when those features are on) instead of `includeZuneRadioArtists`.
The client builds its hint list from each entry's title (`ZuneUI.SearchHintHelper` reads
`Title` and drops duplicates), so an artist feed is enough.

The catalog's `/` is also the HTML landing page, which is what these requests used to get,
so no hint ever showed and no artist could be picked. Startup now rewrites `/?prefix=` to
`PrefixSearchController`, which answers with up to 10 MusicBrainz artists whose name or
alias starts with the prefix (one-letter prefixes get an empty feed, to spare MusicBrainz's
one-request-a-second limit). Only artists are returned, also for the search box.

The marketplace home also asks for `music/chart/zune/musicVideos` and
`music/chart/zune/playlists`; both are empty feeds now (they were 404).

## Not handled

- Albums and songs from the collection may also carry Microsoft ids. No v3.0 album or track
  requests were seen in the capture, so those paths are unchanged.
- nginx caches catalog 404s for 10 minutes and image 404s for an hour, so a fix to one of
  these paths shows up after that, or after the cached file is deleted.
