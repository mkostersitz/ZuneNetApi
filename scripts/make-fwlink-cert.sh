#!/usr/bin/env bash
# Issues a TLS certificate for go.microsoft.com from a private CA, so the Zune
# software's help, privacy, legal, feedback and podcast links (old Microsoft
# fwlink ids, which Microsoft now sends to Bing) can be answered by the private
# server once the Zune PC's hosts file points go.microsoft.com here. Browsers
# upgrade those http links to https, so the server needs a certificate the PC trusts.
#
# The CA is name-constrained to go.microsoft.com only: even if its key leaked,
# it could not be used to impersonate any other site.
#
# Usage: scripts/make-fwlink-cert.sh [output dir]   (default: traefik/local-certs)
# Copy <output dir>/zune-fwlink-ca.crt to the Zune PC and run Set-ZuneFwlinks.ps1.
# See docs/protocol/fwlinks.md.
set -euo pipefail

OUT="${1:-$(dirname "$0")/../traefik/local-certs}"
mkdir -p "$OUT"
cd "$OUT"

if [[ ! -f zune-fwlink-ca.key ]]; then
  echo "Creating CA (valid 10 years)..."
  openssl req -x509 -newkey rsa:2048 -sha256 -days 3650 -nodes \
    -keyout zune-fwlink-ca.key -out zune-fwlink-ca.crt \
    -subj "/CN=Zune Private Server Links CA" \
    -addext "basicConstraints=critical,CA:TRUE,pathlen:0" \
    -addext "keyUsage=critical,keyCertSign,cRLSign" \
    -addext "nameConstraints=critical,permitted;DNS:go.microsoft.com"
  chmod 600 zune-fwlink-ca.key
else
  echo "Reusing existing CA in $OUT"
fi

echo "Issuing go.microsoft.com certificate (valid 2 years)..."
openssl req -newkey rsa:2048 -sha256 -nodes \
  -keyout go.microsoft.com.key -out go.microsoft.com.csr -subj "/CN=go.microsoft.com"
cat > go.microsoft.com.ext <<'EXT'
basicConstraints=critical,CA:FALSE
keyUsage=critical,digitalSignature,keyEncipherment
extendedKeyUsage=serverAuth
subjectAltName=DNS:go.microsoft.com
EXT
openssl x509 -req -in go.microsoft.com.csr -CA zune-fwlink-ca.crt -CAkey zune-fwlink-ca.key \
  -CAcreateserial -days 730 -sha256 -extfile go.microsoft.com.ext -out go.microsoft.com.crt
cat go.microsoft.com.crt zune-fwlink-ca.crt > go.microsoft.com.chain.crt
rm -f go.microsoft.com.csr go.microsoft.com.ext
chmod 600 go.microsoft.com.key

openssl verify -CAfile zune-fwlink-ca.crt go.microsoft.com.crt
echo
echo "Done. Now:"
echo "  1. Serve go.microsoft.com.chain.crt / go.microsoft.com.key from nginx (see docs/protocol/fwlinks.md)"
echo "  2. Copy $OUT/zune-fwlink-ca.crt to the Zune PC and run Set-ZuneFwlinks.ps1"
