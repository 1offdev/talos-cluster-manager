#!/bin/sh
set -eu
cd "$(dirname "$0")"
file="$HOME/.local/share/talos-manager/pid"
if test -f "$file"; then
    pid=$(cat "$file")
    if test -r "/proc/$pid/cmdline" && grep -aq 'Manager.dll' "/proc/$pid/cmdline"; then
        kill -TERM "$pid"
        for attempt in $(seq 1 70); do
            if ! grep -aq 'Manager.dll' "/proc/$pid/cmdline" 2>/dev/null; then break; fi
            sleep 0.5
        done
        if grep -aq 'Manager.dll' "/proc/$pid/cmdline" 2>/dev/null; then echo 'Shutdown timed out.' >&2; exit 1; fi
    fi
    rm -f "$file"
fi
exec ./launch.sh
