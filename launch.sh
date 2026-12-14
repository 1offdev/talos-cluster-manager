#!/bin/sh
set -eu
umask 077
cd "$(dirname "$0")"
export PATH="$HOME/.dotnet:$HOME/.local/bin:$PATH"
data="$HOME/.local/share/talos-manager"
mkdir -p "$data"
if [ -f "$data/pid" ] && kill -0 "$(cat "$data/pid")" 2>/dev/null; then
    echo "Manager process already running, PID $(cat "$data/pid")" >&2
    exit 1
fi
dotnet restore Manager --locked-mode
dotnet publish Manager --no-restore -c Release -o "$data/release"
cd "$data/release"
dotnet Manager.dll --ensure-tools
ASPNETCORE_ENVIRONMENT=Production nohup setsid dotnet Manager.dll --urls http://0.0.0.0:5080 >>"$data/manager.log" 2>&1 </dev/null &
pid=$!
echo "$pid" > "$data/pid"
for attempt in $(seq 1 60); do
    if kill -0 "$pid" 2>/dev/null && curl -fs --max-time 2 http://127.0.0.1:5080/login >/dev/null; then
        echo "Manager running on port 5080, PID $pid"
        exit 0
    fi
    sleep 0.5
done
echo "Check $data/manager.log" >&2
exit 1
