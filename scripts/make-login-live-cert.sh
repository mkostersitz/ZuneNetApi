#!/usr/bin/env bash
# Issues a TLS certificate for login.live.com from a private CA, so the Zune
# software's sign-in library (msidcrl40.dll) can reach the local token service
# in Zune.Net.Login once the Zune PC's hosts file points login.live.com here.
#
# The CA is name-constrained to login.live.com only: even if its key leaked,
# it could not be used to impersonate any other site.
#
# Usage: scripts/make-login-live-cert.sh [output dir]   (default: traefik/local-certs)
# Copy <output dir>/zune-signin-ca.crt to the Zune PC and run Set-ZuneLocalSignIn.ps1.
set -euo pipefail

OUT="${1:-$(dirname "$0")/../traefik/local-certs}"
mkdir -p "$OUT"
cd "$OUT"

if [[ ! -f zune-signin-ca.key ]]; then
  echo "Creating CA (valid 10 years)..."
  openssl req -x509 -newkey rsa:2048 -sha256 -days 3650 -nodes \
    -keyout zune-signin-ca.key -out zune-signin-ca.crt \
    -subj "/CN=Zune Private Server Sign-in CA" \
    -addext "basicConstraints=critical,CA:TRUE,pathlen:0" \
    -addext "keyUsage=critical,keyCertSign,cRLSign" \
    -addext "nameConstraints=critical,permitted;DNS:login.live.com"
  chmod 600 zune-signin-ca.key
else
  echo "Reusing existing CA in $OUT"
fi

echo "Issuing login.live.com certificate (valid 2 years)..."
openssl req -newkey rsa:2048 -sha256 -nodes \
  -keyout login.live.com.key -out login.live.com.csr -subj "/CN=login.live.com"
cat > login.live.com.ext <<'EXT'
basicConstraints=critical,CA:FALSE
keyUsage=critical,digitalSignature,keyEncipherment
extendedKeyUsage=serverAuth
subjectAltName=DNS:login.live.com
EXT
openssl x509 -req -in login.live.com.csr -CA zune-signin-ca.crt -CAkey zune-signin-ca.key \
  -CAcreateserial -days 730 -sha256 -extfile login.live.com.ext -out login.live.com.crt
# Traefik serves the chain so the client can build it without fetching anything.
cat login.live.com.crt zune-signin-ca.crt > login.live.com.chain.crt
rm -f login.live.com.csr login.live.com.ext
chmod 600 login.live.com.key

openssl verify -CAfile zune-signin-ca.crt login.live.com.crt
echo
echo "Done. Now:"
echo "  1. docker compose up -d traefik login   (Traefik picks the certificate up from $OUT)"
echo "  2. Copy $OUT/zune-signin-ca.crt to the Zune PC and run Set-ZuneLocalSignIn.ps1"
