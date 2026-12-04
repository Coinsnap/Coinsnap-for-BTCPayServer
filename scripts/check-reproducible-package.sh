#!/usr/bin/env bash
# Verify that two independent plugin builds of the same commit produce identical packages.
# This intentionally FAILS if the BTCPay PluginPacker embeds nondeterministic timestamps or paths.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
source "$ROOT/plugin-env.sh"
FIRST="$(mktemp -d)"
trap 'rm -rf "$FIRST"' EXIT

cd "$ROOT"
export CI=true TZ=UTC LC_ALL=C
dotnet clean "src/$PROJECT/$PROJECT.csproj" --configuration Release
./pack.sh
find "artifacts/$PROJECT" -type f -name '*.btcpay' -exec cp {} "$FIRST/" \;
first_count="$(find "$FIRST" -name '*.btcpay' | wc -l)"
if [ "$first_count" -ne 1 ]; then
  echo "Expected exactly one compiled .btcpay package, found $first_count" >&2
  exit 1
fi

dotnet clean "src/$PROJECT/$PROJECT.csproj" --configuration Release
dotnet clean "submodules/btcpayserver/BTCPayServer.PluginPacker/BTCPayServer.PluginPacker.csproj" --configuration Release
./pack.sh
PACKAGE="$(find "artifacts/$PROJECT" -name '*.btcpay' -type f | head -n 1)"
test -n "$PACKAGE"
echo "First build:"
sha256sum "$FIRST/"*.btcpay
echo "Second build:"
sha256sum "$PACKAGE"
cmp "$FIRST/"*.btcpay "$PACKAGE"
echo "Reproducible package verified"
