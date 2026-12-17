# Podcasts (`SEID_Catalog`)

- Feed lookup (*confirmed*, seen in the nginx log): `GET {catalog}/v3.2/{locale}/podcast?url={feed address}`. The Zune 4.8 client
  does not escape the feed address, so an address with its own query string
  (`.../feed.aspx?xsl=2&web=/&page=...`) arrives split into several query parameters. The
  server takes everything after `url=` as the address (escaped addresses are unescaped).
- The server fetches the feed and passes the RSS through. A feed that doesn't answer within
  20 s gets 404, so Zune doesn't hang (old Microsoft feeds such as academymobile.microsoft.com
  no longer answer).
- Search: `GET {catalog}/v3.2/{locale}/podcast?q={text}`.

Server: `Zune.Net.Catalog/Controllers/Podcast/PodcastController.cs`.
