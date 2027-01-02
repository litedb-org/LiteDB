#!/usr/bin/env bash
# Checks, before any test runs, that a release run can produce the version it is meant to publish.
# Prints the released version (6.0.0) when the checked-out commit has a stable version tag, otherwise nothing.
set -euo pipefail

if (($# != 2)) || [[ "$2" != true && "$2" != false ]]; then
    echo "Usage: GITHUB_REF=<ref> $0 <release-ref> <publishing: true|false>" >&2
    exit 2
fi

readonly RELEASE_REF="$1"
readonly PUBLISHING="$2"

fail() {
    echo "[RELEASE-REF] $1" >&2
    exit 1
}

# On GitHub, GitVersion takes the branch from GITHUB_REF, not from the checkout. Started from dev, a release
# of master would get a prerelease version and the development-build guard (LITEDB_PREDEV).
case "$GITHUB_REF" in
    "$RELEASE_REF" | "refs/heads/$RELEASE_REF" | "refs/tags/$RELEASE_REF") ;;
    *) fail "This run was started from $GITHUB_REF but releases '$RELEASE_REF'. Choose '$RELEASE_REF' under 'Use workflow from' too." ;;
esac

tags="$(git tag --points-at HEAD | grep -E '^v[0-9]+\.[0-9]+\.[0-9]+$' || true)"
if [[ "$tags" == *$'\n'* ]]; then
    fail "The commit has more than one stable version tag: ${tags//$'\n'/, }."
fi

if [[ -z "$tags" ]]; then
    # Without a tag GitVersion appends the commit count (6.0.0-1831), which NuGet treats as a prerelease.
    [[ "$PUBLISHING" == false ]] || fail "Commit $(git rev-parse HEAD) has no version tag such as v6.0.0. Run the 'Tag version' workflow first."
    echo "[RELEASE-REF] No version tag on this commit: this dry run does not build the version of a release." >&2
    exit 0
fi

echo "${tags#v}"
