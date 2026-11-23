#!/usr/bin/env bash
# Every check of the repository, as the CI runs them (README.md, "Development"): GrandNode's source
# at its pinned tag, the pinned copies, the packages from the lockfiles, the build (analyzers,
# warnings as errors) and the plugin's archive, the coding standard, the tests, what the archive
# holds, and the brand. The end-to-end test needs Docker: e2e/run.sh.
#
#   scripts/check.sh
#
# GrandNode's source goes to $GRANDNODE_DIR, or .grandnode/ in this repository.
set -euo pipefail

root=$(cd "$(dirname "$0")/.." && pwd)
cd "$root"
export CI=true DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1
export GRANDNODE_DIR=${GRANDNODE_DIR:-$root/.grandnode}

echo "== GrandNode's source"
scripts/grandnode.sh "$GRANDNODE_DIR"

echo "== The pinned copies (sdk/, vendor/)"
dotnet run --project tools/Sattleme.Grand.Pins -c Release -- check

echo "== Packages, from the lockfiles"
dotnet restore Payments.Sattleme.sln --locked-mode

echo "== Build (analyzers, warnings as errors), and the plugin's archive"
dotnet build Payments.Sattleme.sln -c Release --no-restore

# After the build: the embedded projects compile copies the build writes (third-party code, not
# formatted here); GrandNode's source, which the projects reference, is GrandNode's.
echo "== Coding standard"
dotnet format Payments.Sattleme.sln --verify-no-changes --no-restore --exclude src/Embedded .grandnode "$GRANDNODE_DIR"

echo "== Tests"
dotnet test tests/Payments.Sattleme.Tests -c Release --no-build

echo "== The archive (the tests check it file by file)"
archive=$(ls artifacts/Release/Payments.Sattleme-*.zip)
python3 -I -m zipfile -l "$archive"
if python3 -I -m zipfile -l "$archive" | grep -E '(Sattleme\.Checkout|NBitcoin\.Secp256k1)\.dll'; then
  echo "the archive holds an assembly of the original names" >&2
  exit 1
fi

echo "== Brand"
scripts/brand.sh

echo "All checks passed."
