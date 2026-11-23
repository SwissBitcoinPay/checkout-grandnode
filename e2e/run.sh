#!/usr/bin/env bash
# The end-to-end test (README.md, "Development"): GrandNode's official image at a pinned digest, on
# LiteDB (its lightest database, a file inside the container), in a container of its own; the
# plugin uploaded from its archive and installed in the admin area, with the test-only fake of the
# SDK (e2e/FakeSdk, never shipped); then e2e/drive.py does what a merchant and a customer do.
# Needs Docker, .NET and python3; GrandNode's source for the build (scripts/grandnode.sh, or
# $GRANDNODE_DIR).
#
#   e2e/run.sh                builds the archives (Release), runs, removes its container
#   SKIP_BUILD=1 e2e/run.sh   uses the archives already in artifacts/Release/
#   E2E_KEEP=1 e2e/run.sh     keeps the container of a failed run, to look at it (it prints its
#                             name and the shop's address; remove it after)
#   E2E_IMAGE=<ref> e2e/run.sh  the same image by another reference (a mirror of Docker Hub), which
#                             must have the pinned digest
#
# It never touches containers, volumes or images that are not its own; the image it pulls is left
# for the next run (removed by the caller when done: docker image rm with the name below).
set -euo pipefail

DIGEST=sha256:2a0a12f2717bda8f12763aeb20230843dd4474be95cea36acf84dae3a809b620
IMAGE=${E2E_IMAGE:-grandnode/grandnode2:2.4.1@$DIGEST}
case "$IMAGE" in
  *@"$DIGEST") ;;
  *) echo "[e2e] $IMAGE is not GrandNode 2.4.1's image at $DIGEST" >&2; exit 2 ;;
esac

root=$(cd "$(dirname "$0")/.." && pwd)
cd "$root"

if [ "${SKIP_BUILD:-}" != "1" ]; then
  dotnet build src/Payments.Sattleme -c Release
  dotnet build e2e/FakeSdk -c Release
fi
plugin=$(ls artifacts/Release/Payments.Sattleme-*.zip)
fake=artifacts/Release/Misc.SattlemeE2e.zip
test -f "$plugin" && test -f "$fake"

shop="sattleme-grandnode-e2e-$(date +%s)-$$"

cleanup() {
  status=$?
  if [ "$status" -ne 0 ]; then
    echo "[e2e] GrandNode's log (last lines):" >&2
    docker logs --tail 150 "$shop" >&2 2>&1 || true
  fi
  if [ "$status" -ne 0 ] && [ "${E2E_KEEP:-}" = "1" ]; then
    echo "[e2e] kept: the shop $shop at http://127.0.0.1:${port:-?}/" >&2
    echo "[e2e] remove: docker rm -f -v $shop" >&2
    exit "$status"
  fi
  docker rm -f -v "$shop" >/dev/null 2>&1 || true
  exit "$status"
}
trap cleanup EXIT

# GrandNode stops itself to restart (after a plugin is uploaded, installed): Docker starts it again,
# on the same port (a port Docker chose would change at each restart). LiteDB: its file in the
# container (GrandNode's appsettings.json: Database:UseLiteDb, a singleton database).
port=$(python3 -I -c 'import socket; s = socket.socket(); s.bind(("127.0.0.1", 0)); print(s.getsockname()[1]); s.close()')
docker run -d --name "$shop" --restart unless-stopped \
  -e Database__UseLiteDb=true \
  -p "127.0.0.1:$port:8080" "$IMAGE" >/dev/null

python3 -I e2e/drive.py --base "http://127.0.0.1:$port" --container "$shop" --plugin "$plugin" --fake "$fake"

# Nothing went wrong in the plugin meanwhile: GrandNode's log (the container's output) holds no
# error or warning entry from its code (a logger of its namespaces, a frame of its stack), but the
# two warnings the underpaid order causes on purpose (its invoice ended underpaid, its cancellation
# by the customer refused). GrandNode's own errors (its e-mails, which no mail server receives here)
# have no frame of the plugin.
if docker logs "$shop" 2>&1 | python3 -I -c '
import re, sys
entries, entry = [], None
for line in sys.stdin:
    if re.match(r"^(fail|crit|warn): ", line):
        entry = [line]
        entries.append(entry)
    elif entry is not None and line.startswith(" "):
        entry.append(line)
    else:
        entry = None
expected = [r"^warn: Payments\.Sattleme\.Services\.PaymentChecker\[0\]\n +sattle\.me: the Bitcoin invoice gn-[0-9a-f]{32} ended underpaid: 100000 of 289000 sats\n$",
            r"^warn: Payments\.Sattleme\.Infrastructure\.CancelOrderGuard\[0\]\n +sattle\.me: the order [0-9]+ was not cancelled: bitcoin came for it, which the merchant settles\n$"]
ours = [entry for entry in entries if re.search(r"(^(fail|crit|warn): |   at )(Payments\.Sattleme|GrandSattleme|Misc\.SattlemeE2e)", "".join(entry), re.M)
        and not any(re.fullmatch(pattern, "".join(entry), re.M) for pattern in expected)]
sys.stdout.write("".join("".join(entry) for entry in ours))
sys.exit(0 if ours else 1)
'; then
  echo "[e2e] the plugin logged errors (above)" >&2
  exit 1
fi
echo "[e2e] all good"
