# Device (player) sign-in

> Work in progress. The Zune HD 4.5 firmware is unpacked, including its
> default registry and certificate stores. Not yet tested on a real player.

## Summary

- The player's service URLs live in its registry under
  `HKLM\SOFTWARE\Microsoft\Zune\Marketplace` (see [endpoints](#endpoints)).
  Catalog, images, mix and social are plain **HTTP**, so router DNS alone can
  send them to this server. Sign-in (`login.live.com/RST2.srf`), commerce,
  inbox and usage reports are **HTTPS**.
- The player can probably only check **SHA-1/MD5** certificate signatures
  (its `crypt32` lists no SHA-256 signature OIDs). Every public CA now issues
  SHA-256 certificates, and we can't add our own CA, so **if the player checks
  certificates, none of its HTTPS hosts can be served** as they are.
- Two ways forward: test whether the player checks certificates at all, or
  change the `SEID_*` registry values (to `http://` or our own host names)
  through the Zune HD 4.5 kernel exploit, if registry changes survive a
  reboot.

## What we know

- **The PC never signs in for the player** (*from the binary*: `ZuneShell.dll`
  `UIDevice.SendMarketplaceCredentials`, `ZuneDBApi.dll`
  `Device.SetMarketplaceCredentials`). During sync the PC writes the account's
  sign-in name and password to the player through the endpoint property
  `eEndpointHostPropertyMarketplaceCredentials` (53). It also writes the user
  GUID and Zune tag. The player then signs in **by itself over its own Wi-Fi**.
- The player reports sign-in failures back on the next sync through
  `eEndpointHostPropertyLastLoginError` (18). That is what raises the PC's
  "device sign-in failed, enter your credentials" dialog
  (`SyncControls.AddDeviceToFailedSignInQueue`), and the separate "GUID
  mismatch" dialog when the player belongs to a different account than the PC.
- The PC does not proxy the player's traffic. `WMZuneDTPTDNS.dll` (desktop
  pass-through DNS) is registered under `Software\Microsoft\Zune\WindowsPhone`
  and is for Windows Phone 7, not Zune players. So the PC's hosts entries and
  the private `login.live.com` CA (see [sign-in.md](sign-in.md)) don't reach the
  player. It resolves names through the Wi-Fi network's DNS, so router DNS
  entries can send it to the server.

## Zune HD firmware 4.5

Source: archive.org item `zune-hd-pavo-firmware`,
`Cab Installer/Zune040500109 (v4.5)/PavoBaseline.cab`. `expand` gives
`ZBoot.bin`, `NK.bin`, `Recovery.bin` and `EXT.bin`, each in Windows CE
`B000FF` format.

| Image | Load address | Modules | Files |
| --- | --- | --- | --- |
| `NK.bin` | `0x80014000` | 146 | 29 |
| `EXT.bin` | `0x81790000` | 109 | 60 |

The `ROMHDR` pointer sits at offset `0x44` after the `ECEC` signature at
`0x40`. Files with attribute `0x800` are compressed with the CE ROM
compressor; module code and read-only data are not.

### Files that matter for sign-in

| File | Image | Compressed | Why |
| --- | --- | --- | --- |
| `default.fdf` | NK | yes | Default registry. The service URLs and Passport settings are probably here. |
| `initobj.dat`, `initdb.ini` | NK | yes | Object store setup. |
| `sysroots.p7b` | EXT | yes | System root certificates. |
| `zuneroots.p7b` | EXT | yes | Zune-specific roots, likely what the service connections trust. |
| `zuneca.p7b` | EXT | yes | Zune CA certificates. |
| `znet_serv.dll`, `zdknet.dll`, `xhttpdll.dll`, `wininet.dll`, `schannel.dll`, `crypt32.dll` | EXT | modules | The network and sign-in code. |

### Sign-in protocol (*from the binary*)

- The player has its own Passport/IDCRL client that speaks the same WS-Trust
  RST protocol as the desktop: strings for
  `http://schemas.microsoft.com/Passport/SoapServices/PPCRL`, WS-Trust
  `2005/02`, `urn:passport:compact`, and XPaths that read
  `RequestSecurityTokenResponseCollection/.../BinarySecurityToken`,
  `.../wsp:AppliesTo/.../wsa:Address`, `.../wst:Lifetime/wsu:Expires`,
  `.../psf:pp/psf:reqstatus` and `S:Fault/S:Detail/psf:redirectUrl`. So
  `Zune.Net.Login`'s RST2 responder is likely close to what the player needs.
- It reads a Passport configuration: `PassportConfig`, `PASSPORT-CONFIG`,
  `PASSPORT-URLS`, `PassportURLs`, `LoginURL`, `LogoffURL`, `DisablePassport`.
- It sends its own commerce sign-in,
  `<SignInRequest xmlns="http://schemas.zune.net/commerce/2009/01"><TunerInfo><ID/><Name/><Type>zun…`,
  which carries the player's tuner information (compare
  [tuner-registration.md](tuner-registration.md)).
- Service endpoints are chosen by id: `SEID_Catalog`, `SEID_Image`,
  `SEID_Commerce`, `SEID_SignIn`, `SEID_Passport`, `SEID_PassportAuthUri`,
  `SEID_Social`, `SEID_Messaging`, `SEID_Mix`, `SEID_Stats`, `SEID_UsageData`,
  `SEID_Lynx`.
- It also posts usage reports (`schemas.zune.net/usage/2008/09`, source type
  `ZuneDevice`) and checks connectivity with
  `http://www.msftncsi.com/ncsi.txt`.
- The service host names are not in the code; they come from the registry
  (next section).

### Unpacking

The compressed files were unpacked with the CE ROM decompressor from
[wince-decompr](https://github.com/KodaSec/wince-decompr) (pure Python, part
of [wince-extractor](https://github.com/KodaSec/wince-extractor)), called on
each `FILESentry` (`ulLoadOffset`, `nCompFileSize`, `nRealFileSize`) after
reading the ROM header as above. wince-extractor's own driver failed on these
images, so we read the table of contents ourselves.

### Endpoints

*From the binary*: default registry `default.fdf`, key
`HKLM\SOFTWARE\Microsoft\Zune\Marketplace`, one string value per service id.

| Value | URL |
| --- | --- |
| `SEID_Catalog` | `http://catalog.zune.net/v3.0/en-US/` |
| `SEID_Image` | `http://image.catalog.zune.net/v3.0/en-US/` |
| `SEID_Mix` | `http://mix.zune.net/v3.0/` |
| `SEID_Social` | `http://socialapi.zune.net/members/` |
| `SEID_Lynx` | `http://social.zune.net` |
| `SEID_Stats` | `http://stats.zune.net/v3.0/en-US/members/` |
| `SEID_UsageData` | `https://stats.zune.net/v3.0/usage` |
| `SEID_Commerce` | `https://commerce.zune.net/` |
| `SEID_SignIn` | `https://commerce.zune.net/account/signin` |
| `SEID_Messaging` | `https://inbox.zune.net/messaging` |
| `SEID_PassportAuthUri` | `https://login.live.com/RST2.srf` |
| `SEID_Passport` | `kdc.xboxlive.com` (the service the RST asks a ticket for, as on the PC) |

So the player signs in with RST2 to `login.live.com` for `kdc.xboxlive.com`,
like the desktop (see [sign-in.md](sign-in.md)), then calls the commerce
`account/signin` with its `SignInRequest`. Its user agent profile is
`http://zune.net/uaprof/ZuneHD.xml`.

### Certificate trust

*From the binary.* Three PKCS#7 stores in `EXT`:

- `sysroots.p7b`: 11 old system roots (VeriSign Class 2/3 PCA, Entrust,
  Equifax, GlobalSign R1 (2014 copy), GTE CyberTrust, ValiCert, RSA Secure
  Server, Thawte Premium/Server).
- `zuneroots.p7b`: 37 roots, the ones above plus Comodo AAA Certificate
  Services, AddTrust External, Baltimore CyberTrust, DigiCert Assured ID /
  Global / High Assurance EV, GeoTrust Global / Primary (G1-G3), GlobalSign R1
  (2028 copy) and R2, Go Daddy Class 2, Starfield Class 2, Microsoft Root
  Authority, Microsoft Root Certificate Authority, thawte Primary (G1-G3),
  VeriSign Class 3 G2-G5, VeriSign Universal Root.
- `zuneca.p7b`: intermediates Microsoft Internet Authority, Microsoft Secure
  Server Authority (both expired 2011), VeriSign Class 3 Secure Server CA - G2.

Some of those roots are still valid (DigiCert, Go Daddy, Starfield, GeoTrust
Primary, thawte Primary, VeriSign G5). But the OID table in `crypt32.dll`
(module in `EXT`) only has `1.2.840.113549.1.1.1`-`.5` (RSA with MD2/MD4/MD5/
SHA-1) and the `1.3.14.3.2.*` family; there is no `sha256WithRSAEncryption`
(`1.2.840.113549.1.1.11`). `rsaenh.dll` mentions `SHA256`, but the certificate
code can't name it. So a current SHA-256 certificate, even for a domain we own
from a CA the player trusts, will most likely fail to verify. *Guess* until
tested on a player.

The device registry is RAM-based (no hive settings); `WriteRegistryToOEM` and
`ReadRegistryFromOEM` are in `NK`, so the OEM layer may save it to flash.
Whether a registry change survives a reboot is unknown.

## Marketplace browsing on the player (*confirmed*)

On 2026-12-16 a Zune HD (firmware 4.5) on the home Wi-Fi browsed Marketplace
through this server, with the LAN's Pi-hole answering the `*.zune.net` hosts
with the server's address. It looked up `dns.msftncsi.com` and then
`catalog.zune.net`, and requested, all over plain HTTP:

- `catalog.zune.net/v3.0/en-US/music/chart/zune/tracks?chunkSize=10`
- `catalog.zune.net/v3.0/en-US/music/featured/albums`
- `catalog.zune.net/v3.0/en-US/music/artist/{id}`, `.../music/album/{id}`
- `image.catalog.zune.net/v3.0/en-US/music/album/{albumId}/primaryImage?width=240&height=240&resize=true`
- `image.catalog.zune.net/v3.0/en-US/music/artist/{artistId}/deviceBackgroundImage?width=480&resize=true&contenttype=image/jpeg`

The two image paths differ from the desktop's (`image/{imageId}`) and
returned 404 until `ImageController` answered them (album art goes through the
same lookup as `image/{id}`, since the album's image id is the album id). Art
still comes back 404 for albums the Cover Art Archive has no picture of, as on
the PC.

The Zune HD only joins 2.4 GHz 802.11b/g networks; before it joined, the
Pi-hole saw no queries from it at all.

## Next steps

1. **Test on a player whether it checks certificates.** Point router DNS for
   `login.live.com` and `commerce.zune.net` at the server, serve TLS 1.0 with a
   SHA-1 self-signed certificate, and watch the nginx log: a POST to
   `/RST2.srf` means it doesn't check; a handshake that stops means it does.
2. **Marketplace browsing**: route the HTTP hosts above with router DNS and
   record what the player requests.
3. If certificates are checked: look at the Zune HD 4.5 kernel exploit
   (Zuneslayer) to rewrite `HKLM\SOFTWARE\Microsoft\Zune\Marketplace` to
   `http://` URLs, and test whether it survives a reboot.

## Open questions

- Whether the player checks the certificate chain and host name at all
  (`znet_serv.dll` / `xhttpdll.dll` certificate flags not traced yet).
- Which TLS versions and cipher suites its `schannel` offers.
- Whether registry changes persist across reboots.
