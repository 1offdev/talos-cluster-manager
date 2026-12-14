#!/bin/sh
# Compatibility entry point. All three pinned clients share one private toolset.
set -eu
cd "$(dirname "$0")/../.."
export PATH="$HOME/.dotnet:$PATH"
exec dotnet run --project Manager -c Release -- --install-tools
