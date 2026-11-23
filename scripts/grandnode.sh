#!/usr/bin/env bash
# GrandNode's source at the commit the plugin is built and tested against (README.md,
# "Development"): the plugin's project references GrandNode's projects, as GrandNode's own plugins
# do (src/Build/Grand.Plugin.props). Shallow and sparse: only the projects the build reads, never
# kept in this repository.
#
#   scripts/grandnode.sh [<directory>]
#
# The directory: the argument, else $GRANDNODE_DIR, else .grandnode/ in this repository (the build
# looks there too: Directory.Build.props). Nothing is fetched when it holds that commit.
set -euo pipefail

REPOSITORY=https://github.com/grandnode/grandnode2
TAG=2.4.1
COMMIT=e3ff098bc3f08fbac09dea0522871b792537e37c

root=$(cd "$(dirname "$0")/.." && pwd)
dir=${1:-${GRANDNODE_DIR:-$root/.grandnode}}

# GrandNode has no Directory.Build.props of its own: without this one, MSBuild would look further
# up and give GrandNode's projects this repository's (its rules, its version). It also leaves the
# audit of GrandNode's packages to GrandNode: they are the host's, the plugin ships none of them
# (README.md, "Dependencies"). Not a file of GrandNode's: git leaves it untracked.
props='<Project>
  <!-- Written by scripts/grandnode.sh: GrandNode builds with its own props (src/Build) only. -->
  <PropertyGroup>
    <NuGetAudit>false</NuGetAudit>
  </PropertyGroup>
</Project>'

if [ -d "$dir/.git" ] && [ "$(git -C "$dir" rev-parse HEAD 2>/dev/null || true)" = "$COMMIT" ] \
  && [ "$(cat "$dir/Directory.Build.props" 2>/dev/null || true)" = "$props" ]; then
  echo "GrandNode $TAG ($COMMIT) in $dir"
  exit 0
fi

rm -rf "$dir"
mkdir -p "$dir"
git -C "$dir" init -q
git -C "$dir" remote add origin "$REPOSITORY"
# A partial clone: the files of the checked-out paths only are downloaded.
git -C "$dir" config remote.origin.promisor true
git -C "$dir" config remote.origin.partialclonefilter blob:none
git -C "$dir" sparse-checkout set --no-cone \
  /.editorconfig \
  /Directory.Packages.props \
  /src/Build/ \
  /src/Core/ \
  /src/Business/ \
  /src/Web/Grand.Web.Common/
git -C "$dir" fetch -q --depth=1 --filter=blob:none origin "$COMMIT"
git -C "$dir" checkout -q FETCH_HEAD

# The tag still names that commit (a tag can move: the commit cannot).
tagged=$(git ls-remote "$REPOSITORY" "refs/tags/$TAG" "refs/tags/$TAG^{}" | awk '{print $1}' | tail -n 1)
if [ "$(git -C "$dir" rev-parse HEAD)" != "$COMMIT" ] || [ "$tagged" != "$COMMIT" ]; then
  echo "GrandNode: expected $TAG at $COMMIT, got HEAD $(git -C "$dir" rev-parse HEAD), tag $tagged" >&2
  exit 1
fi

printf '%s\n' "$props" > "$dir/Directory.Build.props"
echo "GrandNode $TAG ($COMMIT) in $dir"
