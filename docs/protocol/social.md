# Social: inbox, messages, friends, comments, profile

What the Zune 4.8 desktop software sends and expects for its Social pages.
Sources: `ZuneShell.dll` (managed, decompiled with ILSpy 7.2), `ZuneDBApi.dll`
(C++/CLI wrapper `Microsoft.Zune.Messaging.MessagingService`, decompiled) and string
tables of `ZuneNativeLib.dll` (native `IZuneNetMessaging`, which builds the HTTP
requests). Items marked *(guess)* are not yet confirmed against live traffic.

There is no real-time chat in the Zune software. "Social" is the inbox (messages,
friend requests, shared media), the friends list, profile comments, and profile edits.

## Endpoints the client uses

| Endpoint id (`EServiceEndpointId`) | Default host |
|---|---|
| `SEID_Messaging` | `https://inbox.zune.net` (the client adds `/{locale}`, e.g. `/en-US`) |
| `SEID_SocialApi` | `http://socialapi.zune.net` |
| `SEID_Comments` | `http://comments.zune.net` |

All authenticated calls carry `Authorization: WLID1.0 t=...` (Passport `MBI_SSL` ticket).
The native code sends form posts as `application/x-www-form-urlencoded; charset=UTF-8`
and single-value posts as `text/plain; charset=UTF-8`.

The client addresses its *own* member as `/members/{UserGuid}` (the GUID from sign-in)
and other members by Zune tag. The inbox path uses the tag **lower-cased**.

## Inbox (`SEID_Messaging`)

### Unread count
`GET {messaging}/messaging/{tag}/inbox/unreadcount` → plain-text integer. Called right after sign-in.

### List
`ZuneXml.MessagingQueryHelper`: `GET {messaging}/messaging/{tag}/inbox/{RequestType}`
(`RequestType` comes from the UI markup; the server answers any value with the list).
Bypasses cache. Atom feed of entries, each read into `ZuneXml.MessageRoot`:

| Property | Element |
|---|---|
| `MessagingId` | `id` (server uses `urn:x-zune-inboxmessage:{guid}`) |
| `From` | `author/name` (sender's tag; the client builds the tile URL from it) |
| `Type` | `type` — one of `album, card, forums, friendrequest, message, musicvideo, notification, photos, playlist, podcast, song, video, movie, movietrailer` (`SchemaHelper.ToMessageType`) |
| `Subject` | `title` |
| `Received` | `updated` |
| `DetailsLink` | `link` (href of the message's details) |
| `Status` | `status` — exactly `unread` or `read` (`MessageRootHelper`) |
| `Wishlist` | `wishlist` (wishlist messages are only supported for song/album) |
| `MediaId` | `mediaid` |

### Details
`GET {DetailsLink}` → Atom entry read into `ZuneXml.MessageDetails`:
`content` (TextContent), `mediaid`, `link rel=reply` (ReplyLink), `link rel=alternate`
(AltLink), `albumtitle`, `artistname`, `songtitle`, `tracknumber`, `playlistname`,
`podcastname`, `podcasturl`, `podcastmediaid`, `usertile`, `zunetag`, plus
`ForumsMsgUrl`, `NotifSubject`, `NotifSource` for forum/notification messages.

### Acting on a message
`MessagingService.MessageSetRead(url)`, `AcceptFriend(url)`, `RejectFriend(url)` POST a
text body of `READ`, `ACCEPT` or `REJECT`; `MessageDelete(url)` uses HTTP `DELETE`.
*(guess)* The URL is the message's details/reply link; the server accepts both
`.../inbox/details/{id}` and `.../inbox/{id}`.

### Sending (`ComposerHelper.Send`)
`POST {messaging}/messaging/{own tag}/send`, form body:

```
recipients=tag1,tag2&text=...&type=message
```

- `text` is sent only when 1–230 characters.
- With an attachment the `type=message` is replaced by the attachment's properties:
  - default (`song, album, playlist, video, movie, movietrailer, friendrequest`):
    `type={RequestType}&mediaid={guid}&wishlist={True|False}`
  - profile card: `type=card&zunetag={tag}`
  - podcast: `type=podcast&podcasturl=...&podcastmediaid={guid}&podcastname=...`
  - collection playlist: sent through the property-set overload of `Compose` (format not yet seen).
- Optional `&context=...`.
- A friend request is a message with `type=friendrequest`.

Response: the native code reads `Result/Success`, `Result/Result` and
`Result/ResultCategory`. Known categories (error strings in `ZuneNativeLib.dll`):
`ErrorRecipient, ErrorPolicy, ErrorMessage, ErrorLimit, ErrorInternal,
ErrorAuthentication, Unsupported, StorageError, SendError, PolicyNobody,
PolicyFriendsOnly, ParentalControl, OverRecipientLimit, OverMessageThrottle,
OverMessageLimit, OverDailyLimit, InvalidRecipient, InvalidMessage, FriendsLimitSender,
FriendsLimitRecipient, AuthenticationNeeded`. *(guess)* Our server answers
`<Result><Success>True</Success></Result>`.

## Friends (`SEID_SocialApi`)

- List: `GET {socialapi}/members/{tag or guid}/friends` → Atom feed of member entries.
- Remove (`ComposerHelper.ManageFriend`, `FriendAction.Delete` is the only action):
  `POST {socialapi}/members/{own guid}/friends`, text body `delete user {tag}`.
- There is no "add friend" call: friends are added by accepting a `friendrequest`
  message (`ACCEPT`). Our server makes the friendship mutual.

## Profile (`SEID_SocialApi`)

- `GET {socialapi}/members/{tag or guid}` → member entry (`zune:` profile namespace).
- `GET .../members/{x}/usertile` → image (server redirects).
- `GET .../members/{x}/badges` → feed.
- Search (*confirmed*, nginx log): the PC search page sends `GET {socialapi}/{locale}/members?q={text}`
  together with the catalog searches. Answers a feed of member entries whose Zune tag or
  display name contains the text (up to 50). The text arrives escaped twice
  (`q=the%2520pump%2520club`), so the server unescapes it once more.
- Edits (`PropertyEditProfile` → `ComposerHelper.ManageProfile`):
  `POST {socialapi}/members/{own guid}/{field}` with the value, for
  `displayname` (max 15), `location` (30), `status` (60), `bio` (300).
- Tile/background images: `ManageProfileImage` posts an image or a resource id to
  `/members/{own guid}/{TypeName}` (not implemented yet).
- Favorites: see the section below.

## Favorite songs (`SEID_SocialApi`, `SEID_UsageData`)

The profile's Favorites pivot reads `GET {socialapi}/members/{guid}/playlists/BuiltIn-FavoriteTracks`,
an Atom feed shaped like `BuiltIn-RecentTracks` (entries with a `c:track` holding id, title,
primary artist and album). Songs get on the list two ways:

- "Add to favorites" / "Remove from favorites" (menu items on marketplace and profile songs;
  `ComposerHelper.ManageFavorites` in ZuneShell.dll):
  `POST {socialapi}/members/{own guid}/playlists/BuiltIn-FavoriteTracks`, text body
  `add track {id},{id}` or `delete track {id},...`. Only tracks are supported (other media
  types make the client skip the call). The client shows `IDS_FAVORITE(S)_MGMT_NOTIFICATION`
  when the call succeeds.
- The heart rating. Ratings are 0..10 (`RatingConstants`: Unrated 0, HateIt 2, LoveIt 8,
  MaxHateIt 5, MaxLoveIt 10). ZuneService.dll reports a rating as a `trackRate` action in the
  usage report (`POST stats.zune.net/v4.0/usage`, next to `trackPlay`, `trackSkipPlay`,
  `trackAddToCollection`, ...). Seen from the 4.8 client:
  `<action xsi:type="trackRate">` with children `date`, `rating`, `track/title`,
  `track/sequenceNumber`, `track/duration`, `artist/name`, `album/title`. A song the client
  hasn't matched to the catalog has no id in it, only those names; a matched one also carries
  its catalog id. The client sends a rating when it is set and keeps sending the same ratings
  in later reports.

Server: trackRate actions are stored with the plays (`Plays`); the feed takes each song's
latest rating, where love it (6..10) lists the song and hate it or unrated (0..5) doesn't.
Songs without a catalog id get an id made from their names. "Add to favorites" songs are kept
in the `Favorites` collection, one document per member and song.

## Comments (`SEID_Comments`)

- List: `GET {comments}/members/{tag}/comments?startIndex=1&chunkSize=10` → Atom feed
  (entries with `id`, `author/name`, `content`, `updated`).
- Add (`CommentHelper.AddComment`): `POST {comments}/members/{tag}/comments` with the
  comment text; the client reads the new id from `feed/entry/id`.
- Delete: `DELETE {comments}/members/{tag}/comments/{id}`.

## Server implementation

- `Zune.Net.Inbox/Controllers/MessagingController.cs`: send, list, details, READ/ACCEPT/REJECT, delete, unread count.
- `Zune.Net.SocialApi/Controllers/MembersController.cs`: friends, profile edits, comments, favorites.
- `Zune.Net.SocialApi/Controllers/StatsController.cs`: usage reports (plays, hearts).
- MongoDB collections `Messages` (one document per recipient) and `Comments`.
