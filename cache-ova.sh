#!/bin/sh
# Seed the current user's cache without changing the running manager or any VM.
set -eu
umask 077
cd "$(dirname "$0")"
digest=b24fa30f5d08ac41ef60baf96b0db584d4922540b340e00f785bf1a90bcf5614
source=".artifacts/images/$digest.ova"
cache="$HOME/.cache/talos-manager"
mkdir -p "$cache"
staging=$(mktemp "$cache/.vmware.XXXXXXXX")
trap 'rm -f "$staging"' EXIT
cp "$source" "$staging"
if command -v shasum >/dev/null 2>&1; then
    actual=$(shasum -a 256 "$staging")
else
    actual=$(sha256sum "$staging")
fi
if [ "${actual%% *}" != "$digest" ]; then
    echo "OVA checksum mismatch. Existing cache unchanged." >&2
    exit 1
fi
mv "$staging" "$cache/$digest.ova"
echo "Talos v1.14.8 VMware OVA verified and cached."
