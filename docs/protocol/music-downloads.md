# Downloading bought songs

Microsoft's store files are gone, so a song bought on this server downloads as the
member's own copy from their linked OneDrive ([linked-accounts.md](../linked-accounts.md)),
else as the server owner's own copy from a folder of music files on the server.

## The flow

1. The Zune software buys a song with `billing/purchaseasset` (see
   [purchases.md](purchases.md)).
2. It then posts `commerce.zune.net/{locale}/asset/location`:

   ```xml
   <LocationRequest xmlns="http://schemas.zune.net/commerce/2009/01"><LocationInputs><LocationInput>
     <InstanceID>{the song's mediaInstanceId}</InstanceID><LicenseRight>Purchase</LicenseRight>
     <LogToDownloadHistory>true</LogToDownloadHistory>
   </LocationInput></LocationInputs></LocationRequest>
   ```

   The instance id is the song's `TrackInstance` id (`Zune.Xml/Catalog/MediaOffers.cs`), so
   it carries the MusicBrainz recording id.
3. Commerce answers with a `LocationOutput` whose `DownloadUrl` is
   `http://catalog.zune.net/v3.2/{locale}/music/track/{mbid}/song.mp3`, `IsDownloadable`
   true and no license (the files are DRM-free). When the request is signed in and
   `ZUNE_ADMIN_KEY` is set, the URL also carries `?member={member id}&sig={signature}`
   (HMAC-SHA256 of member and recording, `Zune.Net.Shared/Helpers/LinkedMedia.cs`).
4. The catalog looks the recording up on MusicBrainz, then, in order:
   - with a valid signature, finds the member's OneDrive song by artist and title (same
     rules as below), asks the federation service for a download URL
     (`/api/users/{user}/onedrive/items/{id}/download`) and streams the file through,
     passing `Range` on so downloads can resume. The Zune software only fetches http, so it
     never sees OneDrive's https URL.
   - otherwise matches it to a file in the music folder
     (`Zune.Net.Catalog/Library/MusicLibrary.cs`).
   - A song neither has downloads as its 30 second preview, and the catalog log says so
     (`is not in the music library`).

## The music folder

The catalog container reads `/data/music` (environment variable `ZUNE_MUSIC_DIR`);
`docker-compose.yml` mounts `${ZUNE_MUSIC_HOST_DIR:-./music}` there read-only. The folder
is scanned once, the first time a bought song is asked for, so restart the catalog after
adding music.

- MP3, WMA and M4A files are read for their artist, album artist, album and title tags
  (TagLibSharp). Missing tags come from the path, `Artist/Album/NN Title.ext`.
- WMA files under Windows Media DRM (an ASF content encryption object in the header) are
  skipped. Zune Pass subscription downloads and old protected purchases are like that:
  their licenses came from Microsoft's license servers, which are gone.
- Matching: same normalized title (lower case, no accents or punctuation, no leading
  "The"; a title without its "(Remastered)" or " - Live" tail also counts), same artist or
  album artist (or one starting with the other, for "Queen & David Bowie"), then the same
  album first, then the closest length, then MP3 over other formats.

The catalog rights say MP3 for every song, so the library on the server should be MP3: on
HomeServer the WMA and M4A files were converted with ffmpeg (tags kept) when the music
was unpacked.
