# Help, privacy, legal, feedback and podcast links (`go.microsoft.com`)

Not answered by the private server: these links still open Microsoft's pages, and retired
ones end up on Bing.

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

## What was tried

- **Hosts entry for `go.microsoft.com` pointing at the server** (nginx answering Zune's ids,
  passing other fwlinks through, with a certificate from a CA name-constrained to
  `go.microsoft.com`). The server side worked with curl, but on Windows 11 Microsoft Defender
  raised `SettingsModifier:Win32/PossibleHostsFileHijack` for the hosts line and
  `go.microsoft.com` kept resolving to Microsoft (*confirmed* 2026-12-17). Undone.
- **Patching the link address in the client's resource DLLs**: not pursued; the project
  doesn't patch the Zune client for this.
