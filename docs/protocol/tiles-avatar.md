# Tiles and avatars

## Member user tile

After sign-in the client requests
`socialapi.zune.net/{locale}/members/{UserReadID}/usertile`, using the
`UserReadID` GUID from the commerce `SignInResponse` (*confirmed*). The
SocialApi service looks members up by database id, Zune tag or UserReadID and
**redirects** to the picture: the member's own `UserTile` URL, or
`http://tiles.zune.net/tiles/avatar/default.jpg` when there is none.

## tiles.zune.net

`GET /tiles/{type}/{name}` where `type` is `avatar` or `background` and `name`
is a Zune tag or `default` (`.jpg` is appended when missing). Files come from
`Zune.Net.Tiles/Assets/{Avatar|Background}/`.

When there is no file for the name, the service returns a stock picture instead
of 404: `USERTILE-ART-64X64-10.PNG` (avatar, `image/png`) or
`USERBACKGROUND-ART-536X196-10.JPG` (background). The Assets folder was missing
from the container image until commit f477a42, which is why the default avatar
404'd (*confirmed*).

`POST` (uploading a picture) is not implemented.

## Open questions

- How the client uploads a new tile (`POST` body and response).
- Whether players request tiles at a different size.
