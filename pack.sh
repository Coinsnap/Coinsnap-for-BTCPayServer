#!/usr/bin/env bash
set -euo pipefail

ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
source "$ROOT_DIR/plugin-env.sh"

CONFIGURATION="${CONFIGURATION:-Release}"
PROJECT_FILE="$ROOT_DIR/src/$PROJECT/$PROJECT.csproj"
PACKER_PROJECT="$ROOT_DIR/submodules/btcpayserver/BTCPayServer.PluginPacker/BTCPayServer.PluginPacker.csproj"
TARGET_DIR="$ROOT_DIR/src/$PROJECT/bin/$CONFIGURATION/net10.0"
PACKER_OUTPUT="$ROOT_DIR/submodules/btcpayserver/BTCPayServer.PluginPacker/bin/Release/net10.0/BTCPayServer.PluginPacker.dll"

if [[ "${NO_RESTORE:-0}" != "1" ]]; then
  dotnet restore "$PROJECT_FILE"
  dotnet restore "$PACKER_PROJECT"
fi

dotnet build "$PROJECT_FILE" --configuration "$CONFIGURATION" --no-restore \
  --disable-build-servers --maxcpucount:1
dotnet build "$PACKER_PROJECT" --configuration Release --no-restore \
  --disable-build-servers --maxcpucount:1
# The packer zips TARGET_DIR with each file's modification time, so two builds of the same commit would
# differ only in those timestamps. Pin them to the commit time (or SOURCE_DATE_EPOCH) to make the
# .btcpay byte-for-byte reproducible. BSD date takes -r EPOCH, GNU date takes -d @EPOCH.
SOURCE_DATE_EPOCH="${SOURCE_DATE_EPOCH:-$(git -C "$ROOT_DIR" log -1 --format=%ct)}"
STAMP="$(date -u -r "$SOURCE_DATE_EPOCH" +%Y%m%d%H%M.%S 2>/dev/null || date -u -d "@$SOURCE_DATE_EPOCH" +%Y%m%d%H%M.%S)"
find "$TARGET_DIR" -type f -exec env TZ=UTC touch -t "$STAMP" {} +

TZ=UTC dotnet "$PACKER_OUTPUT" "$TARGET_DIR" "$PROJECT" "$ROOT_DIR/artifacts"

echo "Package and checksums are in $ROOT_DIR/artifacts/$PROJECT."
