# Find Album Info (FAI)

Right-click > Find Album Info in the Zune software first asks Microsoft's
metadata redirector where the FAI service lives:

```
GET http://redir.metaservices.microsoft.com/redir/ZuneFAI/?apiVersion=1.0
```

Microsoft still answers this with a 302 to
`fai.music.metaservices.microsoft.com/ZuneAPI/EndPoints.aspx`, but that host no
longer exists, so the feature failed. With the redirector's name mapped to our
server, the client got a 404 instead until the redirect was handled here.

`Zune.Net.MetaServices` now answers the redirect itself with a 302 to
`/ZuneAPI/EndPoints.aspx?apiVersion=1.0` **on the same host the client reached**,
and serves `EndPoints.aspx`:

```xml
<METADATA>
  <ENDPOINTS>
    <ENDPOINT/>
  </ENDPOINTS>
</METADATA>
```

The client gets 302 then 200 (*confirmed*, commits dea8347, 73440e0). Because the
endpoint list is empty, Find Album Info still finds nothing.

Note: the route must match both `ZuneFAI` and `ZuneFAI/`; two routes for the
same action caused an ambiguous-route 500 (fixed in 73440e0). nginx cached the
earlier 404, which had to be purged.

Code: `Zune.Net.MetaServices/Controllers/Redir.cs`, `ZuneApi.cs`.

## Open questions

- The `ENDPOINT` element layout (attributes, which services it lists) and the
  search requests the client makes to those endpoints. Making FAI return
  matches needs that plus a search backend (MusicBrainz would fit).
