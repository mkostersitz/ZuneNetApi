# Device (player) sign-in

> Work in progress. The Zune HD 4.5 firmware is downloaded and its ROM layout
> is read; the compressed files (registry, certificate stores) are not
> unpacked yet.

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
- **No service host names appear in the uncompressed parts** (no
  `login.live.com`, `catalog.zune.net` and so on), so they come from the
  compressed registry or from a configuration the player downloads.

## Next steps

1. Unpack the compressed files (`default.fdf`, the three `.p7b` stores) to get
   the endpoint URLs, whether sign-in uses HTTPS, and which roots it trusts.
2. Find where `znet_serv.dll` sets WinInet/schannel certificate flags, to learn
   whether certificate errors are ignored anywhere.
3. Try marketplace browsing on the player with router DNS entries and record
   what it requests.

## Open questions

- The player's endpoint URLs and whether they use HTTPS.
- Which roots `zuneroots.p7b` holds and whether any of them can still issue.
- Whether the Passport configuration is downloaded (like the PC's
  `clientconfig.passport.net`) and whether its signature is checked.
