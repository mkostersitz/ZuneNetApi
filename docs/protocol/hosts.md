# Host names and routing

The Zune software has its service host names built in. Except for sign-in (see
below) nothing in the client can be re-pointed, so a private server answers the
original names: the Zune PC (or the network's DNS) resolves them to the server,
and Traefik routes each name to one service.

## Host map

| Original host | Service | Notes |
| --- | --- | --- |
| `catalog.zune.net`, `catalog-ssl.zune.net` | `Zune.Net.Catalog` | Music and podcast catalog. |
| `image.catalog.zune.net` | `Zune.Net.Catalog.Image` | Artwork. |
| `commerce.zune.net`, `commerce-ssl.zune.net` | `Zune.Net.Commerce` | Account, billing, tuner. All `POST` with XML bodies. |
| `inbox.zune.net`, `inbox-ssl.zune.net` | `Zune.Net.Inbox` | Messaging. |
| `socialapi.zune.net`, `socialapi-ssl.zune.net`, `comments.zune.net` | `Zune.Net.SocialApi` | Members, friends, badges, profile comments. |
| `tiles.zune.net`, `tiles-ssl.zune.net` | `Zune.Net.Tiles` | Avatar and background pictures. |
| `tuners.zune.net`, `tuners-ssl.zune.net` | `Zune.Net.Tuners` | Client configuration files (`/{locale}/ZunePCClient/{version}/{file}`). |
| `mix.zune.net`, `mix-ssl.zune.net` | `Zune.Net.Mix` | Smart DJ / similar tracks. |
| `login.zune.net`, `login-ssl.zune.net` | `Zune.Net.Login` | Admin endpoint, `ppcrlconfig.bin`. |
| `login.live.com` | `Zune.Net.Login` | Sign-in (`/RST2.srf`). Everything else is passed through to Microsoft. See [sign-in.md](sign-in.md). |
| `live.zune.net` | `Zune.Net.Login` | Only `/{locale}/software/linkCookie.ashx` is answered. See [post-sign-in.md](post-sign-in.md). |
| `redir.metaservices.microsoft.com` | `Zune.Net.MetaServices` | Find Album Info redirect. See [find-album-info.md](find-album-info.md). |
| `toc.music.metaservices.microsoft.com`, `info.music.metaservices.microsoft.com` | nginx cache (same server block as `mix.zune.net`) | Album metadata lookups. |

The traefik rules in `docker-compose.yml` route both `<service>.zune.net` and
`<service>.${DOMAIN_ROOT}`.

Hosts the client calls that we leave alone (failures are harmless):
`sqm.microsoft.com` and `m.webtrends.com` (telemetry), and
`resources.zune.net/shipasserts.xml`.

## Getting the client to the server

- **Zune PC:** hosts-file entries. A `Set-ZunePrivateServer.ps1` script (kept
  outside this repo) maps the service names, and `scripts/Set-ZuneLocalSignIn.ps1` in
  this repo maps `login.live.com` and `live.zune.net` and trusts the sign-in CA.
- **HTTPS:** the `*-ssl` names and `commerce.zune.net` are reached over HTTPS, so
  the PC must trust the server's certificate for them. `login.live.com` uses its
  own private CA that is name-constrained to `login.live.com` only (made by
  `scripts/make-login-live-cert.sh`).
- **Antivirus:** security software can treat these hosts-file changes as a hijack.
  On Windows 11, Microsoft Defender raised `SettingsModifier:Win32/PossibleHostsFileHijack`
  after an entry for a `microsoft.com` name was added (*confirmed* 2026-12-17). Don't let
  it "Remove" the threat: that can reset the whole hosts file and drop every server entry.
  Allow it in Windows Security (Protection history) instead, or undo the change that
  triggered it. The more Microsoft names the hosts file maps, the likelier a detection.
- **Players** don't use the PC's hosts file. See
  [device-sign-in.md](device-sign-in.md).

## nginx in front of Traefik

On the reference deployment an nginx cache owns port 443 and proxies to the
services (and to Microsoft for passed-through `login.live.com` pages).
Microsoft's `login.live.com/login.srf` answers with very large `Set-Cookie`
headers. With nginx's default `proxy_buffer_size` it logged "upstream sent too
big header" and returned **502** to the Zune account pages. Raising
`proxy_buffer_size`/`proxy_buffers` in the default and `login.live.com` server
blocks fixed it (*confirmed*).

nginx also caches error responses: after fixing an endpoint, clear its cache
entry or the client keeps getting the old 404.
