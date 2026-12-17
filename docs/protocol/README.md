# Zune client protocol reference

What we have learned about how the Zune desktop software (Zune 4.8) and the Zune
players talk to the retired Microsoft services, from decompiling and tracing the
client and from capturing its traffic against this server. Each page covers one
area: what the client sends, what it expects back, how we found out, and what is
still unknown.

This is a living reference. **Anyone working on a Zune endpoint adds what they
find here**, in the same change as the code when there is code.

## Pages

| Area | Page | Service in this repo |
| --- | --- | --- |
| Host names and how the client is routed to this server | [hosts.md](hosts.md) | Traefik, nginx cache |
| Desktop sign-in (msidcrl, RST2, DA keys, kdc.xboxlive.com) | [sign-in.md](sign-in.md) | `Zune.Net.Login` |
| What happens right after sign-in (commerce sign-in, user tile, unread count, linkCookie) | [post-sign-in.md](post-sign-in.md) | Commerce, SocialApi, Inbox, Login |
| Account pages: Contact Information, newsletter, privacy | [commerce-account.md](commerce-account.md) | `Zune.Net.Commerce` |
| Billing: credit cards (GetKey, AddCreditCardEx), points bundles, purchase history | [commerce-billing.md](commerce-billing.md) | `Zune.Net.Commerce` |
| Zune Pass tuner (PC and device) registration | [tuner-registration.md](tuner-registration.md) | `Zune.Net.Commerce` |
| Find Album Info (FAI) redirect | [find-album-info.md](find-album-info.md) | `Zune.Net.MetaServices` |
| Tiles and avatars | [tiles-avatar.md](tiles-avatar.md) | `Zune.Net.Tiles`, `Zune.Net.SocialApi` |
| Inbox, messaging and social | [inbox-social.md](inbox-social.md) | `Zune.Net.Inbox`, `Zune.Net.SocialApi` |
| Podcasts: feed lookup, podcast hub, categories | [podcasts.md](podcasts.md) | `Zune.Net.Catalog` |
| Videos and TV: hubs, charts, networks, categories, series, episodes | [video.md](video.md) | `Zune.Net.Catalog` |
| Downloading bought songs (the owner's own music files) | [music-downloads.md](music-downloads.md) | `Zune.Net.Commerce`, `Zune.Net.Catalog` |
| Apps: Zune HD games and apps hub, categories, lists, details | [apps.md](apps.md) | `Zune.Net.Catalog` |
| Catalog data schemas the marketplace UI reads (hubs, collections; how to dump them) | [catalog-schemas.md](catalog-schemas.md) | `Zune.Net.Catalog` |
| Help, privacy and podcast links (go.microsoft.com fwlinks, not answered) | [fwlinks.md](fwlinks.md) | none |
| Device (player) sign-in over Wi-Fi | [device-sign-in.md](device-sign-in.md) | not built yet |

## How to add to this reference

- **Put it in the page for its area**, or start a new page and add it to the table
  above. Keep the same sections where they fit: *Endpoints*, *Request*,
  *Response*, *How we know*, *Open questions*.
- **Say how you know.** Mark each finding as one of:
  - *confirmed*: the real Zune client accepted it, or a capture or trace shows it;
  - *from the binary*: read from strings or disassembly, not yet seen working;
  - *guess*: our best reconstruction, untested.
- **Name the binary and function** when a finding comes from decompiling
  (for example `ZuneService.dll`, `msidcrl40.dll` `VSig_Decrypt_GetRSTR`), and the
  commit that implements it.
- **Record error codes** the client shows and what fixed them. They are the
  fastest way for the next person to recognise the same failure.

### No personal data

Captures and traces of the Zune client are full of personal data. Never copy any
of the following into these pages, commits or PRs: tokens or ticket values
(`t=...`), cookies, PUIDs/CIDs, account names, e-mail addresses, Zune tags of
real people, names, postal addresses, phone numbers, card numbers (even
encrypted ones), keys or session keys. Describe requests by path and element
names, and use placeholders such as `{zuneTag}`, `{token}`, `{UserReadID}`.

## Tools and techniques that worked

- **Fiddler** on the Zune PC, with HTTPS decryption, for the request/response
  pairs. Its session buffer rolls over quickly: export a dump right after
  reproducing.
- **Server logs.** `Zune.Net.Login` logs every RST2 request (password redacted)
  and every reply (token values masked). nginx logs on the server showed
  failures that never reached Fiddler (for example the 502s on `login.srf`).
- **msidcrl trace.** Setting `Trace Level`, `Trace Flags` and `Trace Folder`
  under `HKCU\Software\Microsoft\IdentityCRL\Trace` makes `msidcrl40.dll` write
  `msidcrltrace*.txt`, which names the exact parsing step that failed. This is
  how the `wsu:Id` / `Reference RSTR is missing` problem was found.
- **Decompiling.** The client's managed assemblies (for example
  `ZuneShell.dll`) decompile with ILSpy or dnSpy. `ZuneService.dll` and
  `msidcrl40.dll` are native and need a disassembler; strings alone often give
  element names and error text.
- **API tracing.** A small tracer attached to the running `Zune.exe` that logs
  the arguments of one Win32 call (here `CryptImportKey`) found the
  44-character GetKey prefix after static analysis had stalled.
