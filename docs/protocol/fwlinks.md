# Help, privacy, legal, feedback and podcast links (`go.microsoft.com`)

## What the client does

The marketplace footer (Help, Privacy statement, Legal, Give feedback) and the podcast hub's
"what's a podcast?" and "become a podcaster" links are Microsoft fwlink ids built into the
Zune software (*from the binary*): `http://go.microsoft.com/fwlink` plus a `LinkId` in the
string table of `ZuneMarketplaceResources.dll` (`_DATATABLE.UIB`), for example 157607 and
157608 next to `IDS_PodcastHubTitle`, and 103433 next to the footer button strings.
`ZuneShell.dll` adds the culture (`CultureHelper.AppendFwlinkCulture`, `&clcid=0x409`) and
opens the address in the default browser (`WebUrlCommandHandler` →
`LaunchBrowserForExternalUrl`, `WebHelpCommand` → `ShellExecute`). Nothing goes to a Zune
service, so the catalog can't change these links.

Microsoft now answers retired ids with `302 https://www.bing.com?ref=go&linkid={id}` (no
slash before `?`, *confirmed* with curl 2026-12-17). 103433 still goes to
`privacy.microsoft.com`. The Wayback Machine has no copies of 157607, 157608 or 215333.

## How the private server answers them

The Zune PC's hosts file maps `go.microsoft.com` to the server, and nginx answers it
(*confirmed* with curl through nginx; block in
[fwlinks/go-microsoft.nginx.conf](fwlinks/go-microsoft.nginx.conf)):

| Link | Goes to |
| --- | --- |
| 157607 "what's a podcast?" | Wikipedia's Podcast article |
| 157608 "become a podcaster" | Apple Podcasts for creators |
| 103433 Privacy statement | the server's own page, `/zune-help` |
| any id Microsoft sends to Bing (retired) | `/zune-help` |
| any other path or id | passed through to Microsoft unchanged |

`/zune-help` is a short page saying the marketplace is a private server, what it stores, and
where to get help or report a problem. Browsers upgrade the `http` links to `https`, so nginx
serves a certificate for `go.microsoft.com` from a private CA that is name-constrained to that
one name (`scripts/make-fwlink-cert.sh`).

Setting up the PC: `scripts/Set-ZuneFwlinks.ps1 -ServerIp <server> -CaCertificate zune-fwlink-ca.crt`
(elevated) adds the hosts entry and trusts the CA; `-Remove` undoes both. While the entry is
there, every `go.microsoft.com` link on that PC goes through the server, so they fail if the
server is down.

## Open questions

- The exact ids behind Help, Legal and Give feedback are not decoded yet (they are numbers in
  the compiled markup, not strings). Clicking one shows its `LinkId` in the nginx access log;
  retired ones already land on `/zune-help`.
