# Zune Pass tuner registration

A "tuner" is a PC or device registered to a Zune Pass subscription (Zune Pass
allowed a limited number). The Zune software asks for the registered tuners
after sign-in and on the account pages, and these calls returned 404 until
commit f477a42.

`commerce.zune.net/v2/{locale}/tuner/{action}`, `POST`, namespace
`http://schemas.zune.net/commerce/2009/01`.

| Action | Answer | Status |
| --- | --- | --- |
| `getregistrationinfo` | Empty `GetTunerRegistrationInfoResponse` | Account pages load (*confirmed*). |
| `register` | Empty `RegisterTunerResponse` | *guess* |
| `deregister` | Empty `DeregisterTunerResponse` | *guess* |

Code: `Zune.Net.Commerce/Controllers/TunerController.cs`.

Not to be confused with `tuners.zune.net` (`Zune.Net.Tuners`), which serves the
client configuration files `/{locale}/ZunePCClient/{version}/{file}` such as
`configuration.xml` and `RatingsUS.xml`.

## Open questions

- The real `GetTunerRegistrationInfoResponse` layout (list of tuners, limits).
  It only matters if Zune Pass, and with it device marketplace sync, is ever
  brought back.
- Request bodies of `register`/`deregister` haven't been captured.
