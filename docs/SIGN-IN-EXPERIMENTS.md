# Private Zune sign-in: experiment log

How Zune desktop sign-in was made to work against the private server on HomeServer,
written up as the record of what was tried. Newest conclusion first, then the full arc.

**Bottom line (2026-12-12):** sign-in **works**. `Zune.Net.Login` no longer forwards to
Microsoft — it *is* the token service. It checks a local account in MongoDB and issues its own
WS-Trust tokens, formed so that Zune's `msidcrl40.dll` accepts them. Confirmed signing in on the
x64 PC. This overturns the earlier "sign-in is not achievable" conclusion in
[`ENHANCEMENTS.md` §3](ENHANCEMENTS.md); that section records the dead ends, this file records the way through.

The code lives on the ZuneNetApi fork, branch `claude/project-thread-buzgph`
(github.com/mkostersitz/ZuneNetApi), currently pinned and deployed at commit `6643944`
("Sign the reply Body as #RSTR"). `README.md` in that repo has the user-facing setup steps.

---

## The problem: two independent walls

Zune signs in through its bundled IDCRL 5.0 (`msidcrl40.dll`), which POSTs a WS-Trust
`RequestSecurityToken` to `https://login.live.com/RST2.srf`. Two separate things block it:

1. **Microsoft retired the legacy auth *method*.** The `login.live.com` STS no longer issues a
   token for the legacy username/password (or app-password) flow that IDCRL 5.0 speaks — only the
   modern device flow works, which Zune cannot do. Proven exhaustively (see `ENHANCEMENTS.md` §3:
   every account, MFA on/off, fresh account, direct RST2 probes all fail `0x800478ad` /
   `0x80048821`). **No server that forwards to Microsoft can ever get a token.** This is why the
   community server (which proxies to Microsoft) is also dead for sign-in.

2. **The sign-in endpoint list is signed.** On startup `msidcrl` downloads `ppcrlconfig.bin` from
   `clientconfig.passport.net` and validates Microsoft's XML-DSig signature over it. The unedited
   file is accepted; **any** edit (even a same-byte-length host swap) breaks the signature →
   `msidcrl` rejects it → tight re-download loop → "Unknown Error". So you cannot simply rewrite the
   file to point the client at your own host.

A third, open question hung over everything: *even if we mint our own token, will Zune accept one
not signed by Microsoft?* That is now answered **yes** — see the breakthrough below.

---

## Approaches tried, in order

### A. Byte-patch the config to point at our host — FAILED (wall 2)
`deploy.sh` regenerated `ppcrlconfig.bin` from a Microsoft source file, swapping `live.com` →
`zune.net` (same length), on the assumption that equal length keeps the signature valid. It does
**not**: the signature is over the bytes, not the length. The x64 PC downloaded the edited config in
a 7-GET re-download loop and never POSTed RST2. `Set-ZuneSignIn.ps1`'s companion trick (byte-patch
the local `ppcrlconfig.dll`) was reverted on the next download for the same reason. **Lesson: never
edit the signed config.**

### B. Transparent pass-through proxy — CORRECT CODE, STILL FAILED (wall 1)
Branch `fix/login-rst-proxy` (`1e6c3e8`): `RstController.cs` became a clean reverse proxy to
`login.live.com` — buffers the body so Microsoft gets a real `Content-Length` (it rejects chunked
SOAP), strips hop-by-hop headers, logs only error codes. Verified working server-side: it forwarded
a test RST2 and relayed Microsoft's genuine WS-Trust fault. But because it still asks Microsoft for
the token, wall 1 blocks it unconditionally. A faithful proxy cannot forge what Microsoft won't
issue.

### C. Local token service — WORKS
Branch `claude/project-thread-buzgph`. The pivot (`788ae00`, "Sign in against a local token service
instead of login.live.com"): stop talking to Microsoft for Zune's own sign-in. `Zune.Net.Login`
becomes the STS itself.

---

## The breakthrough: how each wall was beaten

**Wall 1 — don't contact Microsoft at all.** `LocalTokenService` checks the credentials against a
`LocalAccount` stored in MongoDB (`PasswordHasher`) and issues its *own* tokens; the other services
resolve those tokens back to the member through the shared token table. Accounts are created on the
server, so Microsoft's retired policy is simply out of the loop. Non-Zune `login.live.com` traffic is
still passed through to real Microsoft, so ordinary Windows/Office/Store sign-in on the PC keeps
working (`a70053f`, `80ccce6`).

**Wall 2 — leave the config unedited; redirect at the host + TLS layer.** The served
`ppcrlconfig.bin` is kept **exactly as Microsoft signed it** (it points at `login.live.com` /
`login.zunes.me` — that is fine and intended). The Zune PC instead:
- maps `login.live.com` → the private server in its `hosts` file, and
- trusts a private CA that can vouch **only** for `login.live.com` (`make-login-live-cert.sh`),
  so TLS to the redirected host succeeds.

Because the config is never touched, its signature still validates; because the hostname is
redirected, the request still lands on our server. (This is why `deploy.sh` deliberately leaves the
config unpatched when it detects a local STS — see below.)

**The open question, answered — Zune accepts a non-Microsoft token.** `msidcrl` does not validate
the RST2 reply against a Microsoft root. For a device-authenticated (DA) request it derives keys from
the **DA session key** and expects the reply encrypted and signed with those. Our server knows that
session key (it issued the DA token), so it can produce a reply `msidcrl` accepts. Reconstructing the
exact reply was the bulk of the work:
- `d942f97` diagnose how IDCRL derives its DA signing key
- `fb98111` encrypt and sign replies to DA-signed RST2 requests (`DaReplyProtector`, `DaRequestVerifier`)
- `865fd2a` use msidcrl's 24-byte derived keys and canonical-form signed parts
- `b41b13e` give the `kdc.xboxlive.com` token a proof key (without it: `0x80048862`
  `PPCRL_E_UNABLE_TO_RETRIEVE_SERVICE_TOKEN`)
- `8204354` give encrypted reply parts a `wsu:Id`
- `6643944` sign the reply Body as `#RSTR`  ← currently deployed

Auth failures are returned as HTTP 200 with a fault in the body, exactly as `login.live.com` did.
The request body is logged with the password redacted; token values are masked in reply logs.

---

## What is deployed now

- **Pinned commit:** `6643944` on `claude/project-thread-buzgph`, deployed 2026-12-12 via
  `./deploy.sh 6643944` on HomeServer. Build clean, `zune-login-1` running.
- **`deploy.sh` auto-detects the local STS:** if `Zune.Net.Login/Sts/LocalTokenService.cs` exists in
  the checked-out commit it sets `LOCAL_STS=1`, which (a) keeps that commit's own `RstController.cs`
  instead of overlaying `login/RstController.cs`, and (b) leaves `ppcrlconfig.bin` **unpatched**. For
  older proxy commits it still does the swap+overlay.
- **Mode switch:** `Login__Mode=Proxy` reverts the service to forwarding to Microsoft (dead for
  sign-in, but kept for reference). Default is the local STS.

## Setup (from the fork's README)

1. On the server: `./scripts/make-login-live-cert.sh` — creates the `login.live.com`-only CA and the
   cert Traefik serves (in `traefik/local-certs/`, git-ignored).
2. `docker compose up -d traefik login`.
3. Create an account: `docker compose exec login dotnet Zune.Net.Login.dll account add you@example.com YourZuneTag`
   (prompts for the password; `account passwd …` changes it).
4. On the Zune PC (elevated PowerShell):
   `./scripts/Set-ZuneLocalSignIn.ps1 -ServerIp <server IP> -CaCertificate zune-signin-ca.crt`
   — adds the hosts entry, trusts the CA, removes any `clientconfig.passport.net` redirect, and
   checks the `ppcrlconfig` files are still validly signed. `-Remove` undoes it.

## Caveats / open items

- The password and any account creation happen **on the server**; no credential passes through chat.
- The server now holds real sign-in authority for the Zune PC's `login.live.com`. The CA is
  name-constrained to `login.live.com` only, and non-Zune traffic is passed through to Microsoft, but
  this is a bigger surface than the catalog-only setup — keep the CA key on the server only.
- `ppcrlconfig-source.bin` and the old `Set-ZuneSignIn.ps1` byte-patch path are now obsolete for this
  approach (they belong to approach A). Left in place as history.
- Token lifetime defaults to 24 h (`Login:TokenLifetimeHours`); saved sessions re-present the DA
  token and are re-verified against the stored session key.

## References

- Fork: github.com/mkostersitz/ZuneNetApi, branch `claude/project-thread-buzgph` (PR #1), commit `6643944`.
- Server code: `Zune.Net.Login/Sts/` (`LocalTokenService.cs`, `DaReplyProtector.cs`,
  `DaRequestVerifier.cs`, `RstRequest.cs`, `RstResponseWriter.cs`, `PasswordHasher.cs`,
  `AccountCommand.cs`), `Zune.Net.Login/Controllers/RstController.cs`, `Program.cs`,
  `UpstreamProxy.cs`; `Zune.DB/Models/LocalAccount.cs`, `TokenEntry.cs`.
- Client: `scripts/Set-ZuneLocalSignIn.ps1`, `scripts/make-login-live-cert.sh` (in the fork).
- Dead ends and the two-wall proof: [`ENHANCEMENTS.md` §3](ENHANCEMENTS.md).
