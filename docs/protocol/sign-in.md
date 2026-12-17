# Desktop sign-in (msidcrl / RST2)

The Zune software signs in with Windows Live ID through **IDCRL**: its own copy
of `msidcrl40.dll` (version 5.000.740.1) posts WS-Trust SOAP requests to
`https://login.live.com/RST2.srf`. Microsoft stopped accepting this protocol, so
`Zune.Net.Login` now plays the token service itself. Sign-in with the real Zune
client has worked end to end since Dec 12 2026 (*confirmed*).

Code: `Zune.Net.Login/Controllers/RstController.cs`, `Zune.Net.Login/Sts/*`.

## Routing: why the hosts file and not ppcrlconfig

- `msidcrl40.dll` reads its endpoints from `ppcrlconfig`, a PE DLL with the
  config XML as a resource. It checks the file's Microsoft Authenticode
  signature and rejects edited copies, so the client keeps using its cached,
  signed config that names `login.live.com` (*confirmed*). The
  `Resources/ppcrlconfig.bin` in this repo was edited to point at another host
  and its certificate table is broken, so it can never be used.
- Patching `ppcrlconfig.dll` in place has the same problem. A hosts entry for
  `clientconfig.passport.net` makes msidcrl try to download a newer config,
  which also fails its check: remove that entry.
- What works: map `login.live.com` to the server in the hosts file and trust a
  private CA that is **name-constrained to `login.live.com`**. msidcrl uses the
  Windows certificate store, so it accepts the server's certificate.
  `scripts/make-login-live-cert.sh` makes the CA and certificate, and
  `scripts/Set-ZuneLocalSignIn.ps1` sets up the PC (and `-Remove` undoes it).
- Patching the signature check out of `msidcrl40.dll` is the fallback if the
  hosts route ever stops working. It has not been needed.

Because the hosts entry catches *all* `login.live.com` traffic on that PC, the
login service answers only the Zune software and forwards everything else to
Microsoft (`UpstreamProxy.cs`), so Windows, Office and browser sign-in keep
working. A request counts as Zune's when its body contains the Zune IDCRL
HostingApp id `{3650DDED-E884-4C73-8662-CE3A557F1582}` or its user agent contains
`Zune.exe`.

## Flow

1. **Password sign-in.** The user enters name and password. msidcrl posts a
   `ps:RequestMultipleSecurityTokens` with a `wsse:UsernameToken` in the header
   and one `wst:RequestSecurityToken` per service it wants, each with
   `wsp:AppliesTo/wsa:EndpointReference/wsa:Address` and usually a
   `wsp:PolicyReference URI`. The first is always `http://Passport.NET/tb` (the
   DA, "device authentication", token).
2. **Reply.** One `wst:RequestSecurityTokenResponse` per requested service inside
   a `wst:RequestSecurityTokenResponseCollection`.
3. **Service token refresh.** Straight after, msidcrl sends a **lone**
   `wst:RequestSecurityToken` for `kdc.xboxlive.com` (policy `MBI_SSL`, no PKCS10
   or supporting tokens), authenticated with the DA token
   (`xenc:EncryptedData/CipherValue` in the header) and **signed with the DA
   session key**. Saved-password sign-ins on later starts look the same.
   This step needs a protected reply (see below).
4. The client then uses the compact service tickets as
   `Authorization: WLID1.0 t={ticket}&p=` on the Zune services. See
   [post-sign-in.md](post-sign-in.md).

## Reply format (password request)

Built by `RstResponseWriter.Success`. The header layout follows login.live.com
as reproduced by the Escargot project, whose replies this msidcrl version is
known to accept. Details that mattered (*confirmed* by commit a70053f making the
client get past "Unknown Error"):

- `wsa:Action` (`.../RSTR/Issue`) and `wsa:To`, each with a `wsu:Id` and
  `S:mustUnderstand="1"`, then `wsse:Security` with a `wsu:Timestamp`.
- `psf:pp` with `serverVersion`, `PUID`, `configVersion` **16.000.26889.00**
  (older than current client configs, so msidcrl doesn't try to fetch a new
  one), `uiVersion`, `mobileConfigVersion`, `appDataVersion`, `authstate`
  `0x48803`, `reqstatus` `0x0`, `serverInfo`, `cookies`, `browserCookies`
  (`MH`/`MHW` for msn.com and live.com), `credProperties` (CID in **lower
  case**, `AuthMembername`, `Country`, `Language`, flags...) and
  `extProperties`.
- Each RSTR: `wst:TokenType` (`urn:passport:legacy` for the DA token,
  `urn:passport:compact` otherwise), `wsp:AppliesTo`, `wst:Lifetime` (spelled
  exactly so; `LifeTime` broke it), `wst:RequestedSecurityToken`,
  `wst:RequestedAttachedReference` and `wst:RequestedUnattachedReference`
  (a `wsse:Reference URI` of the base64 SHA-1 of the token value), and
  `wst:RequestedProofToken/wst:BinarySecret` where a proof key is due.
- DA token: `xenc:EncryptedData Id="BinaryDAToken0"` with
  `ds:KeyName` `http://Passport.NET/STS` and the token as `CipherValue`. Its
  proof key (24 random bytes, base64) **is the DA session key**; the server
  stores it with the token.
- Compact tokens: `wsse:BinarySecurityToken Id="Compact{n}"` holding
  `t={ticket}&p=`, where `n` is the request index plus one (`Compact2` for
  `RST1`). Tickets use base64 with `!` and `*` for `+` and `/` and no padding,
  because they travel in headers and URLs.
- Proof keys go only to the DA token, `MBI_KEY*` policies and
  **`kdc.xboxlive.com`** (see below).
- Failures are **HTTP 200** with a SOAP fault (`wst:FailedAuthentication`) and
  `psf:error/psf:value`, `Content-Type: text/xml`.

## Protected replies to DA-signed requests

msidcrl only accepts a reply to a DA-signed request if it is encrypted and
signed with keys derived from the DA session key (*confirmed*; implemented in
`DaReplyProtector.cs`, commits fb98111, 865fd2a, 8204354, 6643944):

- Two `wssc:DerivedKeyToken`s, `EncKey` and `SignKey`, each with a fresh
  24-byte `wssc:Nonce`.
- Key derivation: **P_SHA1** (RFC 2246) with secret = DA session key,
  seed = the label `WS-SecureConversationWS-SecureConversation` (the label
  written twice) + nonce, **24-byte keys**. This was established by checking the
  client's own request signature against P_SHA1 and SP800-108 variants
  (`DaRequestVerifier.cs`); only this one matched.
- Cipher: 3DES-CBC (IV prepended), matching the 24-byte key. AES-192/256 are
  configurable (`Login__DaReplyCipher`) but 3DES is what was tested.
- `psf:pp` moves into `psf:EncryptedPP` as `xenc:EncryptedData` `BinaryDAToken1`;
  the body content becomes `xenc:EncryptedData` `BinaryDAToken0`.
- **Every signed part needs a `wsu:Id`**: the Timestamp (`Timestamp`), the
  EncryptedPP's EncryptedData, and `S:Body` with `wsu:Id="RSTR"`. msidcrl's
  `VSig_Decrypt_GetRSTR` looks references up by `wsu:Id`; without them the trace
  shows "no attribute - wsu:Id" and "Reference RSTR is missing"
  (`0x80048109`), and the kdc token is stored empty.
- `ds:Signature` with HMAC-SHA1 over `SignedInfo`, exclusive c14n, SHA-1
  digests, references `#Timestamp`, `#BinaryDAToken1` and `#RSTR`,
  `KeyInfo` pointing at `#SignKey`. msidcrl hashes its own request elements as
  written rather than canonicalized, so we write every signed element already in
  exclusive-c14n form, which makes the digests agree either way.
- A refresh request is a lone `wst:RequestSecurityToken`, and its reply must be a
  bare `wst:RequestSecurityTokenResponse`, not a collection (commit e94281b).

## kdc.xboxlive.com

Zune's sign-in asks for an Xbox Live KDC ticket. It is used for Kerberos
pre-authentication, so msidcrl needs its proof key: without
`wst:RequestedProofToken` it fails with `0x80048862`
(`PPCRL_E_UNABLE_TO_RETRIEVE_SERVICE_TOKEN`), which the Zune UI shows as
`C00D11CD` "Unknown Error". `Login:ProofKeyServices` (default
`kdc.xboxlive.com`, `*` for all) controls which services get one. Nothing on
our side ever uses the KDC ticket.

## Error codes seen

| Code | Meaning | Cause and fix |
| --- | --- | --- |
| `0x80048821` | `PPCRL_REQUEST_E_BAD_MEMBER_NAME_OR_PASSWORD` | Wrong password or unknown account (what we return). |
| `0x80048823` | `PPCRL_REQUEST_E_INVALID_MEMBER_NAME` | No credentials in the request (what we return). |
| `0x80048862` | `PPCRL_E_UNABLE_TO_RETRIEVE_SERVICE_TOKEN` | kdc token without proof key, or a DA reply msidcrl couldn't verify. |
| `0x80048109` | Signature reference missing | Signed parts without `wsu:Id`, or `S:Body` not signed as `#RSTR`. |
| `C00D11CD` | Zune "Unknown Error" wrapper | Shown for any of the above; also for an empty `GetUserResponse` (see [commerce-account.md](commerce-account.md)). |

## Accounts

Local accounts live in MongoDB (`LocalAccounts`, PBKDF2 hashes, optionally
AES-256-GCM encrypted with `ZUNE_DATA_KEY`). Create them with
`dotnet Zune.Net.Login.dll account add {name} {ZuneTag}` or the admin endpoint;
see the README. Each account has a matching Zune member, which is what the
other services resolve tokens to.

## Open questions

- The exact list of services Zune requests in step 1 is in the login logs but
  hasn't been written up here yet; add it, with policies, next time someone
  reads a fresh log.
- Whether any service other than `kdc.xboxlive.com` needs a proof key.
- `Login__Mode=Proxy` forwards to Microsoft and is only useful for capturing
  reference traffic; Microsoft no longer answers it with tokens.
