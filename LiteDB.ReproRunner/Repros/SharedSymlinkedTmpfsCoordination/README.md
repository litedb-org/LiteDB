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

Controls: a database in the qualified directory must attach coordination, and the
same tmpfs directory spelled by its real path must not, in both states.
Known-bad: dev commit `e80e43e6ed1d` (exit 0). Candidate: exit 1. Unexpected
outcomes exit 2. Linux with `/dev/shm` only.

```bash
dotnet run --project LiteDB.ReproRunner/LiteDB.ReproRunner.Cli -- run SharedSymlinkedTmpfsCoordination
```

See `.github/safety/regression-proofs.json` for the pinned proof and permanent guards.
