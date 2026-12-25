#!/usr/bin/env bash
# docs/direct-process-host.md: Direct mode in containers whose account has no directory for .NET's named mutexes
# (current .NET versions keep them below XDG_RUNTIME_DIR or the user's home). Each account creates, checkpoints,
# rebuilds and reopens a database, and Shared mode must refuse with the message that names XDG_RUNTIME_DIR; an
# account that can open Shared fails the run, because it proves nothing about Direct.
# usage: direct-container-accounts.sh [image], after building LiteDB.Tests for net8.0 with TestingEnabled=true
set -euo pipefail

image=${1:-mcr.microsoft.com/dotnet/runtime:8.0}
probe="$PWD/LiteDB.Tests/bin/Release/net8.0/mvcc-probe"
work=$(mktemp -d)
failed=0
account() { # name, then docker run arguments
  local name=$1; shift
  echo "== $name: $*"
  mkdir -m 777 "$work/$name"
  # The files belong to the container's account: remove them from inside.
  if docker run --rm "$@" -v "$probe:/probe:ro" -v "$work/$name:/data" "$image" sh -c \
    'timeout 120 dotnet /probe/SharedMutexHarness.dll mvcc direct-host-container-account /data/test.db -; code=$?; rm -rf /data/* /data/.litedb-admission; exit $code'
  then echo "- Direct as $name: passed" >> "${GITHUB_STEP_SUMMARY:-/dev/null}"
  else echo "::error::Direct as $name failed"; failed=1; fi
}
account numeric-user --user 4242:4242
account www-data --user www-data
account read-only-root --user app --read-only --tmpfs /tmp:mode=1777
rm -rf "$work" || true
exit $failed
