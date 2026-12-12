# Private Zune server: enhancement list

Ideas and open items for the private ZuneNetApi on HomeServer (`~/zune-server`), newest first.
Started 2026-12-10.

## 1. Cache and rate-limit calls to outside services

**Status:** done 2026-12-10. An nginx container (`cache`) now owns port 80 and forwards to Traefik. All timings and rate limits are in `zune-cache.conf`; the cache is on the `zune_zune-cache` volume, and each reply carries an `X-Cache-Status` header. Tested: second requests for genres and artist search came from the cache (HIT, under 1 ms); errors are not cached; Synchronet on 8080 unaffected. Rate limits are in nginx rather than Traefik, so everything is in one file. Still to do: check each key's real quota and tune the timings.

**Why:** ZuneNetApi has no setting to limit calls to Discogs, Last.fm, Taddy or ListenNotes, and some keys have call limits.
Only MusicBrainz is throttled (1.5 s between requests) and cached (1 hour, inside the container, lost on rebuild).
The code expects a cache in front of it, as the community's nginx provides; this setup has none.

| Service | Throttle | Cache | Calls per Zune action |
| --- | --- | --- | --- |
| MusicBrainz | 1.5 s between requests | 1 h in the container | 1 to several per artist or album page |
| Discogs | none | artist data in memory (image service) until restart | 1 per artist page |
| Last.fm | none | none | 1 per similar-artists or similar-tracks list |
| Taddy | none | none | up to 50 per podcast chart load, all at once (`Zune.Net.Catalog/Controllers/Podcast/ChartController.cs`) |
| ListenNotes | none | none | 1 per chart, search or podcast page |

Taddy is the most at risk: a few podcast chart loads could use up a small monthly quota.

**Plan:**
- Add an nginx cache between Traefik and the services, as one more container in `docker-compose.override.yml`. No changes to ZuneNetApi's code, so the pinned, reviewed commit stays as is.
- Cache GET responses for set times, all in one config file. Starting points: podcast chart 1 day, artist and album pages 1 week, images 30 days.
- Keep the cache on a Docker volume so it survives rebuilds.
- Add a Traefik rate limit per service as a backstop.
- Check the real quota for each key in its dashboard and set the timings to match.

## 1a. MusicBrainz "busy" replies break artist search, and get cached for an hour

**Status:** mostly fixed 2026-12-10 (retry patch plus item 1's cache: a search that worked once is served from the cache for 7 days)

The Zune app's artist search ("Zune is temporarily unable to search artists") fails for some names.
- MusicBrainz often answers the server with HTTP 503 "currently busy". The server identifies itself as `Zune/4.8 ( https://github.com/ZuneDev/ZuneNetApi )` (`Zune.Net.Shared/Helpers/MusicBrainz.cs`), the same as every other ZuneNetApi install, and MusicBrainz limits traffic per user agent. The same searches with a different user agent succeeded.
- The disk cache (`/app/bin/cache` in the catalog and mix containers) stores that 503 reply like a good one, so the same search keeps failing for an hour.

**Update 2026-12-10:** `deploy.sh` now gives the server its own user agent (kept in `~/zune-server/musicbrainz-agent`). That did **not** fix it: searches still get 503s. Likelier cause: MusicBrainz allows about 1 request per second per IP address, and each service container (catalog, mix, ...) paces itself separately, so while the Zune app is busy they add up. A search for a common name also makes 2 requests (25 + 15 results).

**Update 2:** deploy.sh now also patches in a retry (2, 4, 8 s) on 503/429, and errors are no longer cached. Test: 3 of 4 searches worked; the 4th failed after retries and was not cached. Remaining option: item 1's nginx cache, or asking MusicBrainz for one page only.

## 2. Test the real Zune app against the server

**Status:** mostly done 2026-12-10

On the x64 PC: Zune starts (basic graphics mode; resize the window if it shows only the background), plays local music, and shows catalog content from HomeServer.
Helpers: `Set-ZuneMediaFolders.ps1` (keeps Zune off OneDrive/iCloud) and `Get-ZuneDiagnostics.ps1`.
Not working: album art for local files (the upstream metaservices service is an empty stub; tag files with MusicBrainz Picard instead) and sign-in (item 3).

## 3. Sign-in through the private server

**Status:** SUPERSEDED 2026-12-12 — sign-in now **works** via a local token service, not by forwarding to Microsoft. See [`SIGN-IN-EXPERIMENTS.md`](SIGN-IN-EXPERIMENTS.md) for the way through. The conclusion below ("not achievable") remains an accurate record of the *forwarding* approach: proxying to Microsoft can never get a token (wall 1), and the config cannot be edited (wall 2). The breakthrough was to stop forwarding — the server issues its own tokens and the client reaches it by redirecting `login.live.com` at the hosts/TLS layer, leaving Microsoft's signed config untouched.

_Original 2026-12-11 conclusion (forwarding approach), kept for the record:_ not achievable; sign-in abandoned (concluded 2026-12-11 after direct endpoint testing). Subscribing to a podcast needs sign-in, so podcast subscribe does not work via the normal flow. Everything else works signed-out.

**Two independent walls, both confirmed by sending the real RST2 request directly to Microsoft (`Test-ZuneRst2.ps1`):**

1. **Microsoft refuses the legacy sign-in itself.** Zune signs in through its bundled IDCRL 5.0 (`msidcrl40.dll`) by POSTing credentials to `https://login.live.com/RST2.srf`. Results for this account:
   - MFA on, app password -> `0x80048821` "passwords do not match" (this endpoint no longer honours app passwords).
   - MFA on, real password -> `0x80048821` "passwords do not match" (under MFA the legacy endpoint won't take the real password).
   - MFA off, real password -> `0x800478ad` "Strong Authentication policy not satisfied" (password accepted, but policy blocks the token).
   - MFA off, real password, Xbox token dropped (`-PassportOnly`) -> still `0x800478ad`. So the policy is account-wide, not Xbox-specific.
   - A brand-new Microsoft account (MFA off) -> still `0x800478ad`. So it is Microsoft-wide policy, not specific to this account: password sign-in on this legacy endpoint is retired for everyone.
   The password check and policy run on Microsoft's servers, so no server-side change or request edit on our side can produce a token. The community server (which forwards to Microsoft) is broken by this same policy.

2. **Zune validates the signed settings file.** Even to redirect sign-in to our own server, `msidcrl` downloads `ppcrlconfig.bin` from `clientconfig.passport.net` and checks Microsoft's XML-DSig signature: the unedited file is accepted (sign-in reaches Microsoft), any address edit is rejected -> tight re-download loop -> "Unknown Error". Confirmed on the x64 PC.

**What was built and works** (kept; harmless, reusable): `login/RstController.cs` (pass-through that logs only error codes), `make-certs.sh` + nginx HTTPS on 443 (zune.net-only CA), `Set-ZuneSignIn.ps1` (trusts the CA), `ppcrlconfig-source.bin` + the `clientconfig.passport.net` redirect. All inert without a working token.

**Only ways left, all rejected as disproportionate for podcast subscribe:**
- Whole-PC `login.live.com` intercept + mint our own token (MITM of all Windows/Office/Store sign-in; against this setup's isolation goal).
- Patch Zune's own `msidcrl40.dll` to skip the signature check, then mint via `login.zune.net` (Zune-scoped but deep reverse-engineering).
- Both also depend on the unproven assumption that Zune accepts a token not signed by Microsoft.

**Better direction (not yet built): unlock podcast subscribe without sign-in.** The subscribe code path in Zune (`SubscribeToPodcastFeed` -> `SubscribeToFeed` -> native `SubscriptionManager.Subscribe`) has no sign-in check in managed code; the "need Live ID" gate is in native/compiled markup. Worth trying the community `FeaturesOverride` "Podcasts" registry key, the protocol-handler subscribe path (`eSubscriptionSourceProtocolHandler`), or adding a podcast by raw RSS URL.

**To restore normal sign-in behaviour:** remove `clientconfig.passport.net` from the PC hosts file (run `Set-ZunePrivateServer.ps1` after dropping that name), and optionally `Set-ZuneSignIn.ps1 -Remove`.


**Update 2026-12-11 (deeper confirmation — the legacy auth *method* is retired, not a request-fidelity bug):**
Tested exhaustively on `mike_zune@outlook.com` (2-step verification on). All paths agree: Microsoft now
honours only the *modern device* auth flow on RST2.srf, and Zune's IDCRL 5.0 can only speak the *legacy
username/password* flow, which is no longer accepted.

- **App password, clean test:** a freshly generated, fully propagated, shape-verified (16 lowercase) app
  password still fails RST2 with `0x80048821` / `0x80041012` "passwords do not match"
  (`wst:FailedAuthentication`). Propagation and a mistyped value are ruled out.
- **IMAP cross-check (`Test-AppPasswordImap.ps1`):** `outlook.office365.com:993` returns
  `NO Basic authentication is disabled`. App passwords are a basic-auth mechanism, which Microsoft turned
  off for personal Outlook.com accounts (late 2024). So there is also no surviving path to independently
  validate an app-password value.
- **Outlook + wlidsvc DO succeed through RST2.srf — but only via the modern device flow:** encrypted
  `BinaryDAToken` + `DerivedKeyToken` HMAC, User-Agent `MSAWindows/55`, modern HostingApp GUIDs
  (e.g. `5d661950-…` for Outlook, `83928489-…` for wlidsvc), no raw password. That token is sealed to
  Microsoft's STS key and provisioned during an interactive MFA sign-in; Zune's IDCRL 5.0 neither produces
  nor consumes it, and it cannot be forged or copied into a Zune request.
- **Request structure is correct (not the problem):** compared field-for-field against the community-
  documented legacy RST2 spec (msndevs/protocol-docs, computernewb msnp-wiki) and real captures — Zune's
  `AuthInfo`, `UsernameToken`, `Passport.NET/tb` (no PolicyReference) and `kdc.xboxlive.com` (`MBI_SSL`)
  all match. The `wst:FailedAuthentication` fault is a *post-parse credential rejection*, which only happens
  if the request parsed and reached password comparison. So no XML edit fixes this.
- **Windows Phone 8 (the only other legacy app-password client available) can't be tested:** its device
  certificates have expired, so TLS fails before auth — an ambiguous failure, not a usable signal.
- The "use an app password for Zune" reminder email Microsoft sends is stale boilerplate tied to the 2-step
  toggle, not a live guarantee the backend still issues a token.

**Final:** legacy username/app-password sign-in on RST2.srf is retired Microsoft-side; only modern device
auth works, which Zune cannot do. Sign-in is permanently unreachable and no server-side change helps.
Podcast subscribe — the original goal — works without sign-in via the `zune://subscribe` handler (§3a).
Test helper kept: `Test-AppPasswordImap.ps1`.

### 3a. Podcast subscribe without sign-in (works 2026-12-11)

Since Microsoft sign-in is dead (above), subscribe is unlocked a different way. Zune's marketplace
"Subscribe" button is gated behind Live ID, but Zune's own `zune://subscribe` protocol handler
(`ZuneUI.Shell.ProcessExternalLink`) takes a different path with **no sign-in check**: it adds the
feed locally via `SubscriptionManager.Subscribe(... eSubscriptionSourceProtocolHandler ...)` and makes
only an anonymous catalog call (`EPassportPolicyId.None`).

- Must launch `Zune.exe` directly; the `zune://` protocol is mapped to the Microsoft Store, so
  `Start-Process zune://...` opens the Store, not Zune.
- Command: `"C:\Program Files\Zune\Zune.exe" -link:"zune://subscribe/?<Title>=<FeedURL>"`
  (cold-starts Zune if closed, then shows a "Subscribe to <Title>?" confirmation).
- The title must contain no literal space (breaks command-line tokenising) and no `=`; `Subscribe-ZunePodcast.ps1`
  encodes spaces as %20 and strips `=`. The real title comes from the feed on refresh.
- Helper: `Subscribe-ZunePodcast.ps1 -FeedUrl <rss> -Title "<name>"` on the Zune PC.
- Confirmed on the x64 PC: subscribes and the show appears under Collection > Podcasts, no Live ID prompt.

## 4. ListenNotes API key

**Status:** done 2026-12-11. The first key (entered 2026-12-10) was rejected; the re-entered key works. Podcast chart and podcast search return 200 through the cache (chart 4.3 s on a miss, under 1 ms on a hit), and the catalog log shows no errors.
To change it later: `ssh -t mikek@homeserver ./zune-server/set-keys.sh`, press Enter at every prompt except ListenNotes.
The cache (item 1) keeps chart and podcast pages for 1 day, so a chart load reaches ListenNotes at most once a day per URL.

## 5. Review report: side-branch -Apply not yet run for real

**Status:** will happen on the first real update

`Sync-ZuneForks.ps1 -Apply` now updates every changed branch and creates new ones. This was only tested in report mode with a simulated change. Check the result the first time a side branch gets new upstream commits.
