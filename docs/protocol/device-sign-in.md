# Device (player) sign-in

> Work in progress: the "Bring sign-in to the Zune player" work is analysing the
> Zune HD firmware and will extend this page.

## What we know

- **The PC never signs in for the player** (*from the binary*: decompiled Zune
  desktop software). During sync it copies the account's sign-in name and
  password onto the player. The player then signs in **by itself over its own
  Wi-Fi**.
- So the PC's hosts entries and the private `login.live.com` CA (see
  [sign-in.md](sign-in.md)) don't reach the player. It resolves names through
  the Wi-Fi network's DNS, so router DNS entries can send it to the server.
- The player trusts only certificates built into its firmware (*guess* until
  the firmware is read). If its sign-in uses HTTPS and checks certificates, a
  private CA can't be added without changing the firmware, and no lasting
  firmware change is known for Zune players. A known exploit on the **Zune HD**
  with firmware 4.5 is the most promising way in; Zune 30/80/120 probably have
  none.
- Marketplace browsing on the player is probably plain HTTP and could work
  before sign-in does.

## Next steps

1. Unpack the Zune HD 4.5 firmware (`nk.bin` and its file system) and find the
   sign-in hosts, whether they use HTTPS, and whether certificates are checked.
2. Record the device's request formats here, compared with the desktop RST2
   flow.

## Open questions

- Which protocol the player uses to sign in (IDCRL like the PC, or another).
- The player's marketplace hosts and request formats.
