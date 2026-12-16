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

sha256() {
  if command -v sha256sum >/dev/null 2>&1; then sha256sum "$@"; else shasum -a 256 "$@"; fi
}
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
sha256 "$FIRST/"*.btcpay
echo "Second build:"
sha256 "$PACKAGE"
if ! cmp "$FIRST/"*.btcpay "$PACKAGE"; then
  # Tell a metadata-only difference (entry order, timestamps) apart from a real content change.
  mkdir "$FIRST/a" "$FIRST/b"
  (cd "$FIRST/a" && unzip -q "$FIRST/"*.btcpay)
  (cd "$FIRST/b" && unzip -q "$ROOT/$PACKAGE")
  if diff -r "$FIRST/a" "$FIRST/b" >/dev/null; then
    echo "Package contents are identical; only ZIP metadata differs." >&2
  else
    echo "Package contents differ:" >&2
    diff -rq "$FIRST/a" "$FIRST/b" >&2 || true
  fi
  exit 1
fi
echo "Reproducible package verified"
