# Right after sign-in

Once msidcrl has its tickets (see [sign-in.md](sign-in.md)) the Zune software makes
a burst of calls. Each of these returned 404 or went to Microsoft at first and
showed up as errors or a missing picture.

## Authorization header

All authenticated calls carry the compact ticket from the RST2 reply:

```
Authorization: WLID1.0 t={ticket}&p=
```

`Zune.Net.Shared/Middleware/WlidMiddleware.cs` takes everything after the
first space and looks it up in the shared token table, so tokens issued by the
login service resolve to the member in every service (*confirmed*). The
`t=...&p=` form is normalized on lookup.

## Calls, in roughly the order seen

| Request | Answer | Status |
| --- | --- | --- |
| `POST commerce.zune.net/{version}/{locale}/account/signin` | `SignInResponse`: `AccountState`, `AccountInfo` (ZuneTag, Xuid, Locale, **UserReadID**, UserWriteID...), `Balances`, `SubscriptionInfo`. Unknown token: 401. | *confirmed* |
| `GET socialapi.zune.net/{locale}/members/{UserReadID}/usertile` | Redirect to the member's tile, or `tiles.zune.net/tiles/avatar/default.jpg`. The client uses the **UserReadID GUID** from the sign-in response, not the Zune tag, so members are looked up by id, tag or UserReadID. | *confirmed* (commits b0fe4b8, 288dc23) |
| `GET inbox.zune.net/{locale}/messaging/{zuneTag}/inbox/unreadcount` | Plain-text integer. | *confirmed* |
| `GET comments.zune.net/members/{zuneTag}/comments` | Atom feed (empty for now). | *confirmed* |
| `GET live.zune.net/{locale}/software/linkCookie.ashx?uid=...` | Opened by the embedded browser (zunehost). On Microsoft's side this started a web sign-in; we answer 200 with an empty HTML page. | *confirmed* (commit 7cb2de2) |
| `commerce.zune.net/v2/{locale}/tuner/getregistrationinfo` | See [tuner-registration.md](tuner-registration.md). | |

## ZuneHost and the xbox.com redirects

After sign-in Zune starts `ZuneHost.exe`, a separate process that hosts an
embedded browser, and points it at `https://live.zune.net/{locale}/software/linkCookie.ashx?uid=...`.

- From the binary: `ZuneService.dll` and `ZuneNativeLib.dll` hold the strings
  `ZuneHost.exe`, `https://live.zune.net` and `%s/software/linkCookie.ashx?uid=%s`
  (next to `MBI_SSL`). `ZuneDBApi.dll` wraps it as `ZuneWebHost` with an event
  sink that only has `OnNavigateComplete` and `OnNavigateError`; nothing reads
  a page body back.
- *Confirmed* (2026-12-16): when `live.zune.net` is **not** mapped to the
  server, the request goes to Microsoft, which today answers with this chain:
  1. `live.zune.net/.../linkCookie.ashx` 301 to `login.live.com/login.srf`
     (`wp=MBI_SSL`, `wreply=https://account.xbox.com/passport/setCookies.ashx?rru=https://live.xbox.com/en-US/Account/Signin`).
     This is the web sign-in seen in the ZuneHost window; with `login.live.com`
     mapped to the server it passes through to Microsoft.
  2. `account.xbox.com/passport/setCookies.ashx` 301 to `www.xbox.com/live`.
  3. `www.xbox.com/en-US/live`: today's "Account with Xbox" marketing page.
  Microsoft folded live.zune.net into Xbox after the Zune shutdown, so none of
  this has anything the client uses.
- *Confirmed*: the server already answers `live.zune.net` (Traefik router
  `login-og`, `Zune.Net.Login/Program.cs`) with 200 and an empty page, over
  HTTP and HTTPS. The HTTPS certificate is the `*.zune.net` one from the
  server's own zune.net CA. A PC only needs the hosts entry, which
  `scripts/Set-ZuneLocalSignIn.ps1` and the modding helper's Private Server mod
  add. A PC whose hosts file maps `login.live.com` but not `live.zune.net`
  shows the xbox.com chain above.
- *Guess*: on Microsoft's side the page set zune.net web cookies so that
  zune.net pages opened later in ZuneHost (account, billing) were signed in.
  The `uid` value was not captured; nothing we serve needs it.

## Open questions

- `SignInResponse` error format for a bad token: we return 401 with
  `AccountState/SignInErrorCode` `0x80070057`; what Microsoft sent is unknown.
- `linkCookie.ashx` presumably set web cookies for the embedded zune.net pages;
  nothing we serve needs them yet (see the ZuneHost section above).
- Whether `OnNavigateError` from ZuneHost changes anything in the UI (for
  example if `live.zune.net` is unreachable) is untested.
