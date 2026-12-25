#!/usr/bin/env bash
# Prints the version that follows the newest stable release tag contained in the checked-out commit.
set -euo pipefail

if (($# != 1)); then
    echo "Usage: $0 <major|minor|patch>" >&2
    exit 2
fi

latest="$(git tag --merged HEAD | grep -E '^v[0-9]+\.[0-9]+\.[0-9]+$' | sort -V | tail -n 1 || true)"
if [[ -z "$latest" ]]; then
    echo "[NEXT-VERSION] The commit contains no stable version tag. Check out the full history with its tags." >&2
    exit 1
fi

IFS=. read -r major minor patch <<< "${latest#v}"
case "$1" in
    major) next="$((major + 1)).0.0" ;;
    minor) next="$major.$((minor + 1)).0" ;;
    patch) next="$major.$minor.$((patch + 1))" ;;
    *)
        echo "[NEXT-VERSION] Unknown version component '$1'." >&2
        exit 2
        ;;
esac

# Prereleases of 6.0.0 are published before v6.0.0 exists: a patch of 5.x on that code would be the wrong release.
announced="$(git tag --merged HEAD | sed -nE 's/^v([0-9]+\.[0-9]+\.[0-9]+)-.*/\1/p' | sort -V | tail -n 1)"
if [[ -n "$announced" && "$(printf '%s\n' "$next" "$announced" | sort -V | tail -n 1)" != "$next" ]]; then
    echo "[NEXT-VERSION] $1 after $latest is v$next, but the commit already has prereleases of $announced. Choose a larger component." >&2
    exit 1
fi

echo "$next"
