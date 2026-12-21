# Storage support

LiteDB keeps a second writer out of a database file with **native admission**:
an OS byte-range lock on the data file (Linux and Windows) or on a sibling lock
file (macOS), taken when a connection opens the file. See
[Direct process host](direct-process-host.md#native-admission) for the protocol.
This page lists where native admission runs, what is refused, and what the
opt-in does. Decisions: D-23 (owner, 2026-12-21) and D-25 to D-28 in the
[decision register](v6-decisions.md).

## Storage classes

Each database file's volume is classified when a connection opens it. A file
that does not exist yet is classified by its directory before anything is
created.

| Class | What | Default | `Admission=unsafe-shared-storage` |
|---|---|---|---|
| Local | A local kernel file system: its locks reach every process of this kernel | Native admission | Native admission (the opt-in changes nothing) |
| Network | NFS, SMB/CIFS, Windows remote drives and UNC paths, macOS volumes without `MNT_LOCAL` | **Refused** | Opens without native admission |
| Virtual | FUSE (any subtype, also `fuseblk`), 9p, virtiofs, WSL drvfs, VM shared folders | **Refused** | Opens without native admission |
| Unknown | A Linux file system that is neither a known local type nor backed by a block device of this kernel (D-25) | **Refused** | Opens without native admission |

Local storage is also refused, with the same opt-in, when its locks are not
enforced: the writer's trial lock through a second file description is granted,
or the lock calls fail (ENOLCK, EINVAL, ENOSYS, EOPNOTSUPP).

The refusal is an `IOException` whose message names the path, the storage
class, the file system, why such storage cannot keep a second writer out, and
the opt-in. A refused create leaves no file.

## Per file system

| Platform | File system | Class | Notes |
|---|---|---|---|
| Linux | ext2/3/4, XFS, btrfs, tmpfs, overlayfs | Local | Known by `statfs` type |
| Linux | ZFS (in-kernel) | Local | `sync=disabled` makes fsync a no-op; LiteDB cannot detect it |
| Linux | exFAT, vfat, f2fs, ntfs3, JFS, NILFS2, UDF and other file systems on a local block device | Local | exFAT and vfat have no journal: metadata can need `fsck` after power loss. Their file IDs are not stable, so the in-process registry keys them by path |
| Linux | GFS2, OCFS2, Lustre, GPFS, BeeGFS | Network | Other hosts write the same storage |
| Linux | NFS (v3, v4), CIFS/SMB, Ceph, AFS, Coda, GlusterFS | Network | `nolock`, `local_lock` and `nobrl` mounts keep locks client-local, and no local check can tell |
| Linux | FUSE: sshfs, bindfs, rclone, `ntfs-3g` (`fuseblk`), any other | Virtual | A default FUSE mount keeps locks inside that mount: the backing directory, a second mount or another machine does not see them. A lock-forwarding mount (for example `bindfs --enable-lock-forwarding`) merges lock owners, which the trial lock detects |
| Linux | 9p (QEMU, WSL2 `/mnt/c`), virtiofs (Docker Desktop, Kata, libvirt), vboxsf | Virtual | Guest locks are not visible to the host or to other guests |
| Linux | WSL1 drvfs and lxfs | Virtual | Recognised by mount type |
| Linux | anything else without a block device | Unknown | |
| Windows | NTFS, ReFS, FAT32, exFAT on a removable, fixed, CD-ROM or RAM drive | Local | FAT file IDs can change on rename; the registry keys FAT volumes by path |
| Windows | UNC paths (`\\server\share`), mapped network drives | Network | Windows share modes still refuse a second writing open on SMB, but not a reader, and not a writer that does not use them |
| Windows | drive type unknown or without a root directory | Unknown | |
| macOS | APFS, HFS+, exFAT, FAT (`msdos`) and any other volume with `MNT_LOCAL` | Local | Locks live on `.litedb-admission/<device>-<inode>.lock` next to the file |
| macOS | smbfs, nfs, afpfs, webdav (no `MNT_LOCAL`) | Network | |
| macOS | macFUSE and other FUSE volumes | Virtual | |
| 32-bit ARM, x86 Linux, other Unixes | any local file system | Local, without native admission | Not refused (D-27): LiteDB has no native lock support for these platforms. Event 1 reports reason `platform`. On Linux, network and virtual mounts are still recognised from the mount table and refused |

## The opt-in

`Admission=unsafe-shared-storage` in the connection string, or
`EngineSettings.Admission = AdmissionMode.UnsafeSharedStorage`, opens network,
virtual and unknown storage the way LiteDB 5.0.21 did. It is unsafe when more
than one process, host or VM writes the file:

- **In one process**, connections still share one engine (the Direct process
  host), one transaction monitor and one commit group, so they cannot corrupt
  each other.
- **Across processes, hosts and VMs**, nothing keeps a second writer out beyond
  the runtime's best-effort file-sharing locks (Windows share modes; a shared
  `flock` on Linux and macOS, which does not exclude another writer). Two
  writers can corrupt the database.
- Event 1 (`OpenedWithoutAdmission`, Warning) of the `LiteDB.Admission` event
  source is raised once per process and file, with the path, the storage class,
  the file system and the reason (`network`, `virtual`, `unknown`,
  `ignored-locks`, `unsupported-locks` or `platform`).
- `$database.nativeAdmission` is `off`, and `nativeAdmissionOff` gives the
  reason, for example `unsafe-shared-storage: network storage (nfs4), network`.
- Legacy Shared keeps its named mutex and `-lock` file; they do not reach other
  hosts or VMs either. Shared one-file (`Shared One File=true`) is refused even
  with the opt-in: its memory-mapped coordination needs one kernel.
- Checkpoint modes 2 and 1 (experimental, D-03) are refused under the opt-in: they
  rely on write ordering that such storage does not guarantee.
- Connections to one file in one process must agree on the setting.

The opt-in does not make durability claims: whether `fsync` reaches stable
storage depends on the server or the FUSE file system (an `async` NFS export,
Samba without `strict sync`, a FUSE file system that ignores fsync).

## Not covered

- Exclusion across hosts and VMs on network or virtual storage (a sidecar lock
  plus an owner record that detects writers in other lock domains) is planned in
  [#3186](https://github.com/litedb-org/LiteDB/issues/3186).
- Synchronised folders (Dropbox, OneDrive, Docker Desktop synchronized file
  shares) keep a separate copy per side. No lock can help; do not share a
  database through them.
- Old LiteDB versions and other applications do not take LiteDB's locks.

## Evidence

- Classification: [StorageClassification_Tests](../LiteDB.Tests/Engine/StorageClassification_Tests.cs).
- Refusal and opt-in: [DirectHostSafety_Tests](../LiteDB.Tests/Engine/DirectHostSafety_Tests.cs),
  [UnsafeSharedStorage_Tests](../LiteDB.Tests/Engine/UnsafeSharedStorage_Tests.cs).
- Real mounts across processes (CI `storage-matrix` job): exFAT and vfat loop
  images, bindfs default and lock-forwarding mounts, loopback NFS, a Windows
  `New-SmbShare` UNC path and a macOS exFAT disk image:
  [RealStorageAdmission_Tests](../LiteDB.Tests/Engine/RealStorageAdmission_Tests.cs).
