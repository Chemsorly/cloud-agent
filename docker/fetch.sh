#!/bin/sh
# fetch <address> <sha256>: downloads an archive, checks it, and unpacks it to /out without its first $STRIP folders.
set -eu
curl -fsSL --retry 3 -o /tmp/archive "$1"
echo "$2  /tmp/archive" | sha256sum --check --quiet
mkdir -p /out
tar xf /tmp/archive -C /out --no-same-owner --strip-components="${STRIP:-1}"
rm /tmp/archive
