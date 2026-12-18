# Linked Accounts (phase 0)

`Zune.Net.Federation` is a small web page on the Zune server where each Zune account links
the streaming and cloud services it already uses. Phase 0 is the platform only: sign-in with
the Zune account, linking and unlinking, encrypted token storage with automatic refresh, a
"Test" button per service, subscription checkboxes for services with no sign-in, and a list of
pending purchases. Nothing shows up in the Zune software yet; later phases add the adapters
that read the linked libraries.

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

## API for other Zune services

All calls need the `X-Zune-Admin-Key` header.

| Call | Returns |
| --- | --- |
| `GET /api/users/{user}/links` | Linked services and their status |
| `GET /api/users/{user}/links/{service}/token` | A fresh access token (refreshed first if close to expiry) |
| `GET /api/users/{user}/subscriptions` | Ticked subscription services |
| `POST /api/users/{user}/purchases` | Adds a pending purchase: `service`, `title`, `storeUrl`, `offer`, `priceText`, `mediaType`, `source` |

## Security notes

- Tokens are encrypted with AES-256-GCM (`enc:v1`), bound to their document and field.
- OAuth uses authorization code + PKCE and a `state` bound to the signed-in Zune account.
- Forms carry antiforgery tokens; the session cookie is HttpOnly and SameSite=Lax.
- Unlink deletes the tokens and calls the provider's revoke endpoint where one exists (Google).
  For the others the page links to the provider's "apps with access" page.

## Tests

`dotnet test Zune.Net.Federation.Tests` runs the page end to end against a throwaway MongoDB
(binary from the EphemeralMongo7 package) and a fake provider. The test project is not in
`ZuneNetApi.sln`, so Docker builds don't download the MongoDB binaries.
