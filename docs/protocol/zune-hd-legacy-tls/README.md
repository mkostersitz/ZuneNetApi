# Zune HD legacy TLS test setup (parked)

This is the setup used on 2026-12-16 to let a Zune HD (firmware 4.5) reach this
server over HTTPS. The player completed the handshake but rejected the
certificate (see [device-sign-in.md](../device-sign-in.md), "Certificate
check"). It was removed afterwards. These files and steps bring it back, for
example after the player trusts our CA.

The player's ClientHello uses the SSLv2-compatible format and TLS 1.0, sends no
SNI, and offers only RC4, 3DES, DES and export ciphers. Current OpenSSL builds
have none of these, so a separate front end with an old OpenSSL handles the
player. Port 443 is split by SNI:

```
:443 (cache, nginx stream + ssl_preread)
  ├─ SNI present ─► cache :8443 (PROXY protocol) ─► existing HTTPS server blocks
  └─ no SNI ─────► legacy-tls :443 (nginx 1.10.3, OpenSSL 1.0.1t, TLS 1.0 3DES/RC4)
                      └─► cache :8444 (HTTPS, Host as SNI) ─► existing server blocks
```

## Files

- `cache.nginx.conf`: replaces the cache container's `/etc/nginx/nginx.conf`.
  It is the image default plus the `stream` block that splits port 443.
- `legacy-tls.nginx.conf`: the old front end's `/etc/nginx/nginx.conf`.

The certificate is not stored here. Make a new one on the server (step 2).

## Re-applying on HomeServer

The paths below are the private deployment's, in `~/zune-server`.

1. Copy the files:
   `legacy-tls/nginx.conf` ← `legacy-tls.nginx.conf`, and
   `zune-nginx.conf` ← `cache.nginx.conf`.
2. Make a SHA-1 certificate, since the player's crypto has no SHA-256. The old
   image's OpenSSL can sign with SHA-1:
   ```sh
   cd ~/zune-server/legacy-tls
   docker run --rm -v "$PWD":/out nginx:1.10.3 sh -c \
     "openssl req -x509 -sha1 -newkey rsa:2048 -nodes -days 3650 -subj /CN=login.live.com \
        -keyout /out/legacy.key -out /out/legacy.crt && chown $(id -u):$(id -g) /out/legacy.*"
   chmod 600 legacy.key
   ```
   To test sign-in for real, issue it from a CA the player trusts instead.
3. In `zune-cache.conf`, move every HTTPS server block off port 443, and log the
   real client address:
   ```sh
   sed -i -E "s/^( *)listen 443 ssl( default_server)?;/\1listen 8443 ssl proxy_protocol\2;\n\1listen 8444 ssl\2;/" zune-cache.conf
   ```
   Then add these lines before the first `ssl_certificate`:
   ```nginx
   set_real_ip_from 127.0.0.1;
   real_ip_header proxy_protocol;
   ```
4. In `docker-compose.override.yml`, add this volume to the `cache` service:
   ```yaml
      - /home/mikek/zune-server/zune-nginx.conf:/etc/nginx/nginx.conf:ro
   ```
   Then add the new service:
   ```yaml
     legacy-tls:
       image: nginx:1.10.3
       volumes:
         - /home/mikek/zune-server/legacy-tls:/etc/nginx/legacy:ro
         - /home/mikek/zune-server/legacy-tls/nginx.conf:/etc/nginx/nginx.conf:ro
       networks:
         - backend
       restart: unless-stopped
   ```
5. Copy the override and `zune-cache.conf` into `ZuneNetApi/` and
   `ZuneNetApi/local/` as `deploy.sh` does, then run
   `docker compose -p zune up -d legacy-tls cache`. A later `./deploy.sh` keeps
   it, because it copies the same files.

Check it with an old client, which should get `HTTP/1.1 200 OK`:

```sh
docker run --rm --network host nginx:1.10.3 sh -c \
  "printf 'GET /v3.0/en-US/music/featured/albums HTTP/1.1\r\nHost: catalog.zune.net\r\nConnection: close\r\n\r\n' \
   | openssl s_client -quiet -connect <server>:443 -tls1 -cipher DES-CBC3-SHA 2>/dev/null | head -1"
```

The front end logs each request with its protocol and cipher
(`docker logs zune-legacy-tls-1`).

## Sending only the player's sign-in here (Pi-hole v5)

`login.live.com` must keep resolving to Microsoft for the PCs, since the login
service's own passthrough uses it. Pi-hole v5 can't give one client a different
answer for a name, so the test used blocking instead:

1. Give the player a fixed address on the router (it was `192.168.88.27`).
2. In Pi-hole, create a group (`zune-player`), add the player's address as a
   client in that group only, and add `login.live.com` as an exact blacklist
   entry in that group only.
3. Make blocked names answer with the server's address: set
   `BLOCKINGMODE=IP-NODATA-AAAA` in `pihole-FTL.conf`, and in the container's
   environment set `FTLCONF_LOCAL_IPV4` and `FTLCONF_BLOCK_IPV4` to the server's
   address. The image sets `FTLCONF_LOCAL_IPV4=0.0.0.0`, which overrides the
   file. Recreate the container.

The side effect is that ads blocked on every device then resolve to the server
instead of `0.0.0.0`.
