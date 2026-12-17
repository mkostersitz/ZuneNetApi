# Catalog data schemas (what the marketplace UI reads)

The Zune 4.8 PC marketplace pages are UIX markup compiled to UIB and stored as resources
in `ZuneMarketplaceResources.dll`. Each catalog response the UI understands is described
there by three things:

- a **data query** with the URL pieces (`ResourceType`, `Representation`, defaults such
  as `ClientType`), built into a URL by `ZuneXml.CatalogServiceQueryHelper`
  (`ZuneShell.dll`): `{catalog endpoint}/{ResourceType}/{Id}/{Representation}/?...`
  plus `clientType`, `cost`, `store`, `chunkSize`, `count`, `startIndex`, `orderby`;
- a **data type** with typed properties;
- a **data mapping** from an XPath in the response to each property. XPaths have no
  namespace prefixes, so the Atom and Zune namespaces don't matter to the client.

The schema resources are `MARKETPLACEDATA.SCHEMA.XML` (music, apps, hubs, collections),
`PODCASTDATA.SCHEMA.XML`, `VIDEODATA.SCHEMA.XML` (movies, TV, video hub),
`RECOMMENDATIONSDATA.SCHEMA.XML` and `WMISDATA.SCHEMA.XML`. Despite the name they are UIB,
not XML. `scripts/uib-schemas.py` prints them (needs `pip install pefile`):

```
python scripts/uib-schemas.py "C:/Program Files/Zune/ZuneMarketplaceResources.dll" VIDEODATA.SCHEMA.XML
```

It follows the loader in ZuneDev/MicrosoftIris
(`UIX/Microsoft/Iris/Markup/CompiledMarkupLoader.cs`): the strings and type/property
import tables live in the shared `_DATATABLE.UIB` resource.

## Hubs (*from the binary*)

| Query | URL | Result |
| --- | --- | --- |
| `PodcastMarketplacePodcastHubQuery` | `music/hub/podcast` | `FeatureList` (see [podcasts.md](podcasts.md)) |
| `MarketplaceFlexHubDataQuery` | `music/hub/{Representation}?clientType=PC/Windows` | `FlexHubData` |
| `MarketplaceFeatureCollectionQuery` | `music/collection/features/{id}` | `FeatureList` |
| `MarketplaceAlbumCollectionQuery` | `music/collection/albums/{id}` | `AlbumList` |
| `MarketplaceMusicVideoCollectionQuery` | `music/collection/musicvideos/{id}` | `MusicVideoList` |
| `MarketplacePodcastCollectionQuery` | `podcastCollections/{id}` | `PodcastList` |

`FlexHubData` (the music and video "flex" hubs): `/feed/title`, `/feed/sortTitle`,
`/feed/id`, `/feed/backgroundImage/id`, collections in `/feed/entry` (each a `Feature`
whose `/link/type` is one of the `...collection` types and `/link/target` its id) and
`/feed/templates/template` (`/mimeType`, `/templateName`; the views are `FlexHubA`,
`FlexHubB`).

`Feature`: `/title`, `/sortTitle`, `/content`, `/link/target`, `/link/type`, `/image/id`.
`EditorialList` adds `/editorialItems/editorialItem` (items) and its own `/link/target`,
`/link/type`.
