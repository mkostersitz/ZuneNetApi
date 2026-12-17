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

## Open questions

- `SignInResponse` error format for a bad token: we return 401 with
  `AccountState/SignInErrorCode` `0x80070057`; what Microsoft sent is unknown.
- `linkCookie.ashx` presumably set web cookies for the embedded zune.net pages;
  nothing we serve needs them yet.
