# Inbox, messaging and social

> Work in progress: the "Re-enable Zune social and messaging" work is filling in
> this page as it decompiles the client's messaging code. Add findings here.

## inbox.zune.net

Paths are `/{locale}/messaging/{zuneTag}/...` (also without the locale).

| Request | Answer today | Status |
| --- | --- | --- |
| `GET .../inbox/unreadcount` | Plain-text integer, unread messages for the member. Asked for right after sign-in. Members are found by id or tag. | *confirmed* (b0fe4b8; the action used to be misspelled `UnreadCont`) |
| `GET .../inbox/list` | Atom feed of `MessageRoot` entries (subject, from, received, type, status, wishlist, media id, details link). | Placeholder data |
| `GET .../inbox/details/{id}` | `MessageDetails` (text, alt link, sender tag and tile). | Placeholder data |
| `POST .../send` | Form fields `recipients`, `type`, optional `mediaid`, `wishlist`. Sender must match the token's member. | Accepted but not stored yet |

## socialapi.zune.net / comments.zune.net

Atom feeds in the Zune profiles namespace, `/{locale}/members/...`:

| Request | Answer today |
| --- | --- |
| `GET members/{zuneTag}` | Member profile. |
| `GET members/{id or tag or UserReadID}/usertile` | Redirect to the tile; see [tiles-avatar.md](tiles-avatar.md). |
| `GET members/{zuneTag}/friends` | Feed of friends' profiles. |
| `GET members/{zuneTag}/comments` | Empty feed (served for `comments.zune.net`). |
| `GET members/{zuneTag}/badges` | Badge feed. |
| `GET members/search?q=` | Members whose tag contains the query. |
| `GET /html2text.ashx/touFragments/LiveTOU_{locale}.htm` | Windows Live terms of use as plain text. |

## Chat

Not yet established. No zune.net chat endpoint has been seen in captures so far.
The only related code is `/NotRST.srf` in `Zune.Net.Login`, which forwards
Messenger-style credentials (`X-User`/`X-Password`) to the Escargot project's
server and stores the `X-Token` it returns. Record here what the client's
messaging code shows.

## Open questions

- Message types and the full `send` form (attachments of songs, playlists,
  friend requests).
- How friend requests are sent and accepted.
- Profile edits (tag, bio, location) and where the client posts them.
