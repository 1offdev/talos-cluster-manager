#!/bin/sh
set -eu
test "$(uname -sm)" = "Linux aarch64"
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
cd "$work"
# Microsoft .NET 11 release metadata, SDK 11.0.101, linux-arm64
curl --fail-with-body --proto '=https' --proto-redir '=https' -sSL --max-time 300 \
    https://builds.dotnet.microsoft.com/dotnet/Sdk/11.0.101/dotnet-sdk-11.0.101-linux-arm64.tar.gz -o sdk.tar.gz ||
    { head -c 512 sdk.tar.gz >&2; exit 1; }
echo 'cb8d2352cd729ecfdbf77df0f4fcd35304913bf4a6ad446c07a83b88190a51ec95a643372deca51e5d5ae24a7e539f347daefb7f8b3a20daf7c84d7d6847de7e  sdk.tar.gz' | sha512sum -c -
mkdir -p "$HOME/.dotnet"
tar -xzf sdk.tar.gz -C "$HOME/.dotnet"
"$HOME/.dotnet/dotnet" --list-sdks
