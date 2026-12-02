#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")"
docker run --rm -u "$(id -u):$(id -g)" -e DOTNET_CLI_HOME=/tmp -e NUGET_PACKAGES=/tmp/nuget -v "$PWD:/src" -w /src mcr.microsoft.com/dotnet/sdk:10.0 dotnet build -c Release -o /src/build
printf '\nBuild output: %s/build/Jellyfin.Plugin.TorrentStream.dll\n' "$PWD"
