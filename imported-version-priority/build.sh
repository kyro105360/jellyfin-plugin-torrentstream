#!/usr/bin/env bash
set -euo pipefail

projectRoot="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
docker run --rm \
  -v "${projectRoot}:/src" \
  -w /src \
  mcr.microsoft.com/dotnet/sdk:10.0 \
  dotnet publish Jellyfin.Plugin.ImportedVersionPriority.csproj \
    --configuration Release \
    --output /src/build
