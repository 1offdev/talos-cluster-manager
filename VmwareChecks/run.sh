#!/bin/sh
# End-to-end govc contract test. Only the loopback simulator receives VM operations.
set -eu
export PATH="$HOME/.dotnet:$PATH"
cd "$(dirname "$0")/.."
case "$(uname -sm)" in
    'Linux aarch64') arch=arm64; hash=efe4aa048ac9d04abf5b393ff03e5a5f5fa5fabcf05f33a74e1c6ab70bfd4b8e ;;
    'Linux x86_64') arch=x86_64; hash=4c79fd49d94ffdb7a9095350ff71f38e77e90036bd0bc26b50362219ac88fd13 ;;
    *) echo "Unsupported architecture" >&2; exit 1 ;;
esac
work=$(mktemp -d)
cleanup() {
    if [ -n "${manager:-}" ]; then kill "$manager" || :; wait "$manager" || :; fi
    if [ -n "${sim:-}" ]; then kill "$sim" || :; wait "$sim" || :; fi
    rm -rf "$work"
}
trap cleanup EXIT
curl --fail-with-body -sSL --proto '=https' --proto-redir '=https' --max-time 180 -o "$work/vcsim.tgz" \
    "https://github.com/vmware/govmomi/releases/download/v0.56.2/vcsim_Linux_${arch}.tar.gz" ||
    { head -c 512 "$work/vcsim.tgz" >&2; exit 1; }
echo "$hash  $work/vcsim.tgz" | sha256sum -c -
tar -xzf "$work/vcsim.tgz" -C "$work" vcsim
openssl req -x509 -newkey rsa:2048 -nodes -days 1 -subj '/CN=Test CA' -addext 'basicConstraints=critical,CA:TRUE' \
    -keyout "$work/root.key" -out "$work/root.pem" 2>"$work/openssl.log"
openssl req -new -newkey rsa:2048 -nodes -subj '/CN=simulator' -keyout "$work/key" -out "$work/leaf.csr" 2>>"$work/openssl.log"
printf 'subjectAltName=IP:127.0.0.1\nbasicConstraints=CA:FALSE\nextendedKeyUsage=serverAuth\n' >"$work/ext"
openssl x509 -req -in "$work/leaf.csr" -CA "$work/root.pem" -CAkey "$work/root.key" -days 1 \
    -extfile "$work/ext" -out "$work/cert" 2>>"$work/openssl.log"
if [ "${1:-}" = "--browser" ]; then
    browser=1
    set -- -username temporary-fixture -password temporary-fixture-password
else
    browser=0
    set --
fi
"$work/vcsim" "$@" -l 127.0.0.1:0 -tlscert "$work/cert" -tlskey "$work/key" -dc 2 -folder 1 -pool 2 -api-version 8.0 > "$work/env" &
sim=$!
for i in $(seq 1 50); do
    port=$(sed -n 's|.*@127\.0\.0\.1:\([0-9]*\)/sdk .*|\1|p' "$work/env")
    if [ -n "$port" ]; then break; fi
    sleep 0.1
done
test -n "$port"
if [ "$browser" = 1 ]; then
    dotnet publish Manager -c Release -o "$work/published" --no-restore
    export TALOS_MANAGER_HOME="$work/data" TALOS_MANAGER_KEYS="$work/keys" TALOS_MANAGER_KEYCHAIN=off
    appport=$(python3 -c 'import socket; s=socket.socket(); s.bind(("127.0.0.1",0)); print(s.getsockname()[1])')
    dotnet "$work/published/Manager.dll" --urls "http://127.0.0.1:$appport" > "$work/manager.log" 2>&1 &
    manager=$!
    for i in $(seq 1 80); do
        curl -sf "http://127.0.0.1:$appport/healthz" >/dev/null && break
        sleep .25
    done
    python3 Checks/vcenter_setup.py "$appport" "$port" "$work"
else
    dotnet run --project VmwareChecks -- "$port" "$work/root.pem"
fi
