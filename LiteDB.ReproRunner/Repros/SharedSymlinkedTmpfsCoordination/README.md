# Symlinked tmpfs directory and mapped Shared coordination

Mapped Shared read coordination is limited to qualified local filesystems
(ext2/3/4, XFS, Btrfs, NTFS, ReFS, APFS); tmpfs keeps the protected protocol.
The known-bad volume check enumerated mounts with `DriveInfo.GetDrives()` and
picked the longest mount *name* that prefixes the database path. A directory on
a qualified volume that is a symlink into `/dev/shm` therefore qualified by its
spelling, and a database actually stored on tmpfs attached mapped coordination
(`<db>-shared-state` appears after the connection's repeated reads).

The candidate classifies the filesystem that holds the path itself (`statfs`
through `new DriveInfo(path)`, nearest existing parent for new files) and no
longer enumerates mounts. That enumeration is also what crashed processes on
.NET 8/9 macOS when several threads opened Shared connections at once
(`getmntinfo` is not thread-safe, dotnet/runtime#122637); the regression-proof
workflow runs on Linux only, so that crash is guarded by
`SharedConcurrentOpen_Tests` in the macOS CI jobs instead.

Every connection pins the lease-file Shared protocol (`shared one file=false`), whose mapped
state file `<db>-shared-state` is what the repro observes. Under phase 3's one-file default no
such file is ever created, so the positive control failed and the repro exited 2. The
known-bad build has no one-file protocol and ignores the unknown key, so it runs the same
lease-file protocol as before and there is no meaningful one-file variant of this repro. The
one-file default's volume selection through a symlinked tmpfs directory is guarded by
`SharedOneFileDefaultAvailability_Tests.Default_volume_selection_uses_canonical_path`.

Controls: a database in the qualified directory must attach coordination, and the
same tmpfs directory spelled by its real path must not, in both states.
Known-bad: dev commit `e80e43e6ed1d` (exit 0). Candidate: exit 1. Unexpected
outcomes exit 2. Linux with `/dev/shm` only. The qualified directory is the
runner's shared database root, which ReproRunner creates under its build output in
the checkout (or `$TMPDIR` when the repro runs standalone). Run from a checkout on
ext2/3/4, XFS or Btrfs: on tmpfs or overlayfs the positive control cannot attach
coordination and the repro exits 2.

The package variant needs the known-bad commit packed into a local feed first
(see `docs/rules/safety-evidence.md`); the Regression proof workflow does this itself:

```bash
python .github/scripts/regression_proof.py pack-known-bad \
  --commit e80e43e6ed1d27ef307f7c3737b89df12db32a57 --feed "$PWD/artifacts_temp/knownbad-feed"
export RestoreAdditionalProjectSources="$PWD/artifacts_temp/knownbad-feed"
dotnet run --project LiteDB.ReproRunner/LiteDB.ReproRunner.Cli -- run SharedSymlinkedTmpfsCoordination
```

See `.github/safety/regression-proofs.json` for the pinned proof and permanent guards.
