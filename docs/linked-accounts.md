# Linked Accounts (phases 0 and 1)

`Zune.Net.Federation` is a small web page on the Zune server where each Zune account links
the streaming and cloud services it already uses. Phase 0 is the platform only: sign-in with
the Zune account, linking and unlinking, encrypted token storage with automatic refresh, a
"Test" button per service, subscription checkboxes for services with no sign-in, and a list of
pending purchases. Phase 1 adds the first adapter, OneDrive (below); the other services
still only link.

## What each service supports

| Service | How it links | Phase 0 test |
| --- | --- | --- |
| OneDrive | Microsoft identity OAuth, personal accounts (`Files.Read`) | Names the music folder, its item count and first few items. Defaults to OneDrive's Music special folder, which can be a different folder than the one called "Music" (e.g. "Music 1"); If the drive has no Music special folder (a read-only app can't create one), the test falls back to a top-level `/Music`. Set **Music folder** on the OneDrive row to pick another. |
| Spotify | OAuth + PKCE (development-mode app: Premium owner, 5 users) | Counts saved songs |
| YouTube | Google OAuth (`youtube.readonly`) | Counts playlists |
| Amazon Music | Login with Amazon | Reads the Amazon profile; the music API itself is a closed beta |
| Apple Music | MusicKit on the Web in the page returns a Music User Token | Counts library songs |
| iCloud, Apple TV, Prime Video, Movies Anywhere, Disney+, Hulu, ESPN | No sign-in exists: checkboxes | none |

## Running it

The `federation` service in `docker-compose.yml` serves the page on port 8068 and on
`accounts.${DOMAIN_ROOT}` through traefik. It needs:

| .env name | What |
| --- | --- |
| `ZUNE_DATA_KEY` | Same key as the login service. Checks Zune passwords and encrypts tokens. Without it linking is off. |
| `FEDERATION_PUBLIC_BASE_URL` | The address people open the page at, e.g. `https://accounts.<your tailnet>.ts.net`. Redirect URIs are built from it. |
| `ZUNE_ADMIN_KEY` | Optional. Turns on the `/api` endpoints for other Zune services. |
| `ONEDRIVE_CLIENT_ID`, `ONEDRIVE_CLIENT_SECRET` | From an Entra app registration |
| `SPOTIFY_CLIENT_ID`, `SPOTIFY_CLIENT_SECRET` | From the Spotify developer dashboard |
| `YOUTUBE_CLIENT_ID`, `YOUTUBE_CLIENT_SECRET` | From a Google Cloud OAuth client (Web application) |
| `AMAZONMUSIC_CLIENT_ID`, `AMAZONMUSIC_CLIENT_SECRET` | From a Login with Amazon security profile |
| `APPLE_MUSIC_TEAM_ID`, `APPLE_MUSIC_KEY_ID`, `APPLE_MUSIC_PRIVATE_KEY` | Apple Developer Program team, MusicKit key id and the .p8 text (`\n` for newlines) |

A service with no client ID shows as "Not set up on this server". After signing in, the
**Setup** page lists the exact redirect URI to register for each provider.

## Choosing the address (open question from the spec)

Every provider checks the redirect URI against what was registered:

- Microsoft and Spotify accept https, or plain http only for loopback (`http://127.0.0.1`).
- Google needs https on a real domain name (no IP addresses, no `.local`).
- MusicKit on the Web needs the page served over https.

So the page needs one stable https name with a certificate browsers trust. Two options to try:

1. **Tailscale HTTPS**: `tailscale serve` (or `tailscale cert`) on HomeServer gives
   `<machine>.<tailnet>.ts.net` a real certificate. Only devices on the tailnet can reach it,
   which is fine: the provider only redirects the browser.
2. **A subdomain you own** (for example under zunes.me) pointed at HomeServer through
   Pi-hole, with a Let's Encrypt DNS-challenge certificate.

Testing: set `FEDERATION_PUBLIC_BASE_URL`, register the redirect URI from the Setup page, press
**Link**, then **Test**. If a provider refuses the redirect URI it says so on its own page.

On HomeServer the nginx `cache` container owns port 443, so it needs a `server` block for the
chosen name that proxies to the `federation` container (port 8080) with `X-Forwarded-Proto`
and `X-Forwarded-Host` set.

## Purchases (redirect and return)

No service lets an outside app complete a purchase. Commerce will add a pending purchase
through the API when Buy is pressed on a linked item; the page shows it with **Open store**,
**I bought it** and **Cancel**. Phase 0 has an **Add a test purchase** form to try the flow.

## Phase 1: OneDrive in the Zune software

Linking OneDrive starts an index of the music, pictures and videos folders, kept in the
`OneDriveItems` collection and refreshed every 30 minutes (or with **Scan now**).

- **Folders**: the Music folder works as for the Test button. Pictures defaults to
  OneDrive's Pictures special folder, Videos to a top-level `/Videos`; both can be set on
  the OneDrive row. Changing a folder re-indexes that kind from scratch.
- **Delta sync**: each folder is read with Graph's `delta` query and the delta link is
  kept (`OneDriveIndexState`), so later scans only read what changed. An expired link
  (HTTP 410) starts over.
- **Songs**: MP3, WMA and M4A. Tags come from OneDrive's `audio` facet; missing ones come
  from the path (`Artist/Album/NN Title.ext`), as for the server's music folder. WMA files
  under Windows Media DRM (checked from the ASF header) are listed as protected and never
  offered.
- **Tags in the file**: Graph's `audio` facet doesn't carry MusicBrainz ids, so each song's
  file is read once (and again when it changes) for the ids Picard and other MusicBrainz
  taggers write: ID3v2.3/2.4 `UFID` (owner `http://musicbrainz.org`) and `TXXX`
  "MusicBrainz Album Id" / "MusicBrainz Artist Id" in MP3, `MusicBrainz/Track Id`,
  `/Album Id`, `/Artist Id` attributes in WMA, and iTunes freeform `MusicBrainz Track Id`
  etc. in M4A. Only the tag block is read: the first 64 KB, the whole ID3 tag or ASF header
  when it is longer (up to 4 MB, cover art included), or for M4A the `moov` box wherever it
  sits. A song with a recording id is identified from it, with no search. Up to 1000 files
  per scan; the MusicBrainz search below only takes songs whose files were read.
- **MusicBrainz**: each song without ids in its tags is looked up (recording, artist and
  album) so it can be listed by its recording id. Up to 250 per scan, one search every 10 seconds: MusicBrainz allows
  about one a second per address and the catalog's marketplace pages share it, so these
  lookups stay in the background. When MusicBrainz answers busy (503/429) they pause for 5
  minutes, and after 3 pauses the rest wait for the next scan; other failures are retried
  after 6 hours.
- **Pictures and videos** are indexed (JPEG, PNG, GIF, BMP; WMV, MP4, M4V, AVI, MOV) for
  later phases; nothing serves them yet.
- **Unlinking** OneDrive, or linking a different Microsoft account, deletes the index.

What the Zune software sees (needs `ZUNE_ADMIN_KEY` set for catalog and commerce, which
`docker-compose.yml` passes on):

- **Buying a song you have in OneDrive costs 0 points.** An album costs only the songs you
  don't have yet. The purchase is recorded with `Source` `onedrive`.
- **Purchase history** (`purchaseHistory` Track feed, `verifypastpurchase`) also lists the
  OneDrive songs MusicBrainz identified, so the Zune software offers to download them again.
- **Downloads** come from OneDrive: commerce adds the member id and a signature to the song
  URL, and catalog streams the member's file over plain http (see
  [protocol/music-downloads.md](protocol/music-downloads.md)).

## API for other Zune services

All calls need the `X-Zune-Admin-Key` header.

| Call | Returns |
| --- | --- |
| `GET /api/users/{user}/links` | Linked services and their status |
| `GET /api/users/{user}/links/{service}/token` | A fresh access token (refreshed first if close to expiry) |
| `GET /api/users/{user}/subscriptions` | Ticked subscription services |
| `GET /api/users/{user}/onedrive` | OneDrive index counts and each folder's last scan |
| `GET /api/users/{user}/onedrive/items/{itemId}/download` | `{url, name, size, mimeType}`: a short-lived download URL (404 for DRM-protected files) |
| `POST /api/users/{user}/purchases` | Adds a pending purchase: `service`, `title`, `storeUrl`, `offer`, `priceText`, `mediaType`, `source` |

## Security notes

- Tokens are encrypted with AES-256-GCM (`enc:v1`), bound to their document and field.
- OAuth uses authorization code + PKCE and a `state` bound to the signed-in Zune account.
- Microsoft, Google and Spotify always show their account picker (`prompt=select_account`,
  `show_dialog=true`), so a browser signed in to one account can link another.
- Forms carry antiforgery tokens; the session cookie is HttpOnly and SameSite=Lax.
- Unlink deletes the tokens and calls the provider's revoke endpoint where one exists (Google).
  For the others the page links to the provider's "apps with access" page.

## Tests

`dotnet test Zune.Net.Federation.Tests` runs the page end to end against a throwaway MongoDB
(binary from the EphemeralMongo7 package) and a fake provider. The test project is not in
`ZuneNetApi.sln`, so Docker builds don't download the MongoDB binaries.
