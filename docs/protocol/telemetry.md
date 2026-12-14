# Telemetry: usage pings, SQM uploads, ship asserts

The Zune 4.8 desktop software reports usage to three Microsoft hosts that no longer
exist. Left alone, every call fails DNS (Fiddler shows `502 DNS Lookup Failed`). The
private server answers them with an empty reply instead, keeps nothing and logs
nothing: the query strings and bodies carry machine and user ids.

Sources: string tables of the files under `C:\Program Files\Zune` (ASCII and UTF-16),
and live traffic.

| Host | Request | Sent by | Our answer |
|---|---|---|---|
| `m.webtrends.com` | `GET /{dcs id}/dcs.gif?dcsuri=...&WT.z_event=...` (WebTrends SmartSource tag; one per user action, e.g. `syncstart`) | `ZuneShell.dll`, `ZuneService.dll`, `ZuneMBR.dll` | `200`, 1x1 GIF (`empty_gif`) |
| `sqm.microsoft.com` | `POST /sqm/{app}/sqmserver.dll` with a `.sqm` file (aggregate counters). Apps seen: `windows` (ZuneNss.exe), `wince` (ZuneWmdu.dll), `ZuneV2` (setup) | `ZuneNss.exe`, `ZuneWmdu.dll`, `ZuneSetup.exe` | `200`, empty body |
| `resources.zune.net` | `GET /shipasserts.xml`: which internal asserts the client should report (`ZuneShipAsserts/@id`, `ZuneShipAsserts/Assert`, parsed by `ZuneSA.dll`) | `ZuneNativeLib.dll` | `200`, `<ZuneShipAsserts id="0"></ZuneShipAsserts>` (report nothing) |

Any other path on these hosts gets `404`. `resources.zune.net` also served device
firmware; the private server does not, so a firmware mirror's hosts entry (from
zuneupdate.com) takes priority over ours.

## Where it is set up

- nginx: the telemetry `server` block in `zune-cache.conf` on HomeServer
  (`access_log off`, nothing proxied to the services).
- Zune PC hosts file: `Set-ZunePrivateServer.ps1 -Apply` maps `m.webtrends.com` and
  `sqm.microsoft.com` to the server, and `resources.zune.net` only when no other entry
  maps it.
- The SQM client honours `HKLM\Software\Microsoft\SQMClient\UploadUrlMap` and
  `CorporateSQMURL` too, but the hosts entry is enough and needs no registry change.
