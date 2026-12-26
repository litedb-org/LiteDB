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
| Virtual | FUSE (any subtype except `fuseblk` on a local block device), 9p, virtiofs, WSL drvfs, VM shared folders | **Refused** | Opens without native admission |
| Unknown | A Linux file system that is neither a known local type nor backed by a block device of this kernel (D-25) | **Refused** | Opens without native admission |

Local storage is also refused, with the same opt-in, when its locks are not
enforced: the writer's trial lock through a second file description is granted,
or the lock calls fail (ENOLCK, ENOSYS, EOPNOTSUPP).

Only the visible mount of a path counts. An `ntfs-3g` drive that systemd mounts on
demand lies over an `autofs` mount on the same directory, and is still local.

The refusal is an `IOException` whose message names the path, the storage
class, the file system, why such storage cannot keep a second writer out, and
the opt-in. A refused create leaves the directory unchanged: no database file
and no `.litedb-admission` directory, in Direct, Shared and coordinated mode.

Common hosted setups that are refused by default, each with the same opt-in,
are listed in the [migration guide](migration-v6.md#network-and-virtual-storage).

## Per file system

Native admission runs on Windows, on macOS and Linux on x64 and ARM64, and on
Linux on 32-bit ARM (armv7, glibc 2.28 or later and musl; D-27, D-31). The
classes below apply there. Other platforms are in the last row.

| Platform | File system | Class | Notes |
|---|---|---|---|
| Linux | ext2/3/4, XFS, btrfs, tmpfs, ramfs | Local | Known by `statfs` type, without reading the mount table |
| Linux | overlayfs | Local | Locks live on the overlay inode: a process that writes the `upperdir` directly, outside the overlay, is not kept out |
| Linux | ZFS (in-kernel) | Local | `sync=disabled` makes fsync a no-op; LiteDB cannot detect it |
| Linux | exFAT, vfat (`msdos`), f2fs, ntfs3, ntfs, JFS, NILFS2, UDF, ISO 9660, squashfs, EROFS, HFS/HFS+, UFS, bcachefs, reiserfs | Local | Known by `statfs` type, so a sandbox that hides `/proc` or `/sys` does not matter. exFAT and vfat have no journal: metadata can need `fsck` after power loss. A rename can change their file IDs; a rebuild therefore re-registers the file by the ID it has at the live path |
| Linux | other file systems on a block device of this kernel | Local | Recognised from `/proc/self/mountinfo` and `/sys/dev/block` |
| Linux | `fuseblk` on a block device of this kernel (`ntfs-3g`, `exfat-fuse`) | Local | One daemon serves the device for every process (D-30). A driver that ignores locks fails the writer's trial lock and is refused like any storage that does not enforce them |
| Linux | GFS2, OCFS2, Lustre, GPFS, BeeGFS, Oracle ACFS | Network | Cluster file systems: other hosts write the same storage. A Veritas cluster (CFS) mount is not told apart from a local VxFS one |
| Linux | NFS (v3, v4), CIFS/SMB, Ceph, AFS, Coda, GlusterFS | Network | `nolock`, `local_lock` and `nobrl` mounts keep locks client-local, and no local check can tell |
| Linux | other FUSE: sshfs, bindfs, rclone, `fuse-overlayfs`, any other | Virtual | A default FUSE mount keeps locks inside that mount: the backing directory, a second mount or another machine does not see them. A lock-forwarding mount (for example `bindfs --enable-lock-forwarding`) merges lock owners, which the trial lock detects |
| Linux | 9p (QEMU, WSL2 `/mnt/c`), virtiofs (Docker Desktop, Kata, libvirt), vboxsf | Virtual | Guest locks are not visible to the host or to other guests |
| Linux | WSL1 drvfs and lxfs | Virtual | Recognised by mount type |
| Linux | anything else without a block device, or a sandbox that denies `fstatfs` | Unknown | |
| Windows | NTFS, ReFS, FAT, FAT32, exFAT on a removable, fixed or RAM drive | Local | Both the drive type and the file system name must be local. The name is the one the file system reports about itself: a user-mode driver that reports `NTFS` or `FAT32` (a Dokan mirror, some cloud drives) is taken at its word. FAT file IDs can change on rename; a rebuild re-registers the file by its new ID. For a RAM disk that is not registered with the mount manager (ImDisk) Windows gives no path name. LiteDB then uses the full path you opened, and does not see that a junction or `subst` drive leads to the same file: it refuses the second spelling as an alias |
| Windows | UNC paths (`\\server\share`), mapped network drives, Cluster Shared Volumes (`CSVFS`) | Network | Windows share modes still refuse a second writing open on SMB, but not a reader, and not a writer that does not use them |
| Windows | WinFsp FUSE drives (file system name `FUSE-…`) | Virtual | |
| Windows | any other file system, also on a local drive letter (Dokan, cloud and `rclone` drives, CD-ROM), or an unknown drive type | Unknown | |
| macOS | APFS, HFS+, exFAT, FAT (`msdos`) and any other volume with `MNT_LOCAL` | Local | Locks live on `.litedb-admission/<device>-<inode>.lock` next to the file. On FAT and exFAT file IDs are not stable, so admission is per directory: **one writer per folder** (D-33, see below). On every macOS volume the lock files are in the database's directory: moving an open database into another directory is unsupported. A volume that is mounted read-only (a `.dmg` image) cannot get a lock file and needs none: `ReadOnly=true` opens a database there, see [read-only volumes](#macos-read-only-volumes) |
| macOS | smbfs, nfs, afpfs, webdav (no `MNT_LOCAL`) | Network | |
| macOS | macFUSE and other FUSE volumes | Virtual | |
| x86 Linux, FreeBSD and other Unixes, glibc before 2.28 on 32-bit ARM | any local file system | Local, without native admission | Not refused (D-27): LiteDB has no native lock support for these platforms, and the warning reports reason `platform`. On Linux the mount table of the real path (symlinks resolved) still recognises network and virtual mounts, which are refused unless opted in; `$database` then names the storage. Any other format there counts as local, including formats this table does not list (OrangeFS, PVFS2), so checkpoint modes 2 and 1 are accepted on it. Where the storage cannot be classified (other Unixes, no mount table), `nativeAdmissionOff` ends with `; storage not classified` and checkpoint modes 2 and 1 are refused. No `.litedb-admission` directory is created |

## macOS FAT and exFAT: one writer per folder

On macOS, FAT (`msdos`) and exFAT volumes do not give a file a stable ID. On macOS 26
an empty file has a provisional ID until it gets its first cluster. On macOS 15 a FAT32
file with data can keep its provisional ID and get another one while it is open, and
exFAT IDs are a counter for each file the kernel has in memory, not stored with the file. A lock named by the file ID could
therefore let a second writer in. LiteDB does not key admission there by a file ID, a
path or a hashed name. Every database in a directory takes its native admission on the
directory's one lock file, `.litedb-admission/dir.lock` (owner decision D-33):

- **One writer per folder.** While a process has a database of a folder open for
  writing (Direct or Shared), another process cannot open any database of that folder,
  the same one or another, except as a Shared peer of the same Shared database.
- **Read-only Direct openers coexist** (D-24). Processes that open databases of a
  folder read-only, the same database or different ones, do not refuse each other,
  but they refuse a writer in that folder, and a writer refuses them.
- **One process** can write several databases of one folder: each database has its own
  host, and all of them share the folder's lock. If that process already holds the
  folder read-only, opening a database there for writing is refused while another
  process reads in that folder.
- **A Shared database must be the only open database of its folder.** Its peers in other
  processes open it under any spelling (NFC or NFD, any case), because the volume
  resolves all of them to the name it stores. In the same process, opening another
  database of that folder is also refused.
- **Spellings and renames.** Inside one process, one database is keyed by the path the
  volume stores, so every spelling of the name finds the same host. Every open also
  compares its file with that of every host of the process on these volumes, by the
  volume's current name (`F_GETPATH`) and the file ID, both read at that moment: one
  file has one host. So, in the same process:
  - an open database that was renamed or moved (also into another directory, also to
    the other Unicode normalization) is refused as an alias under its new name;
  - opening its old name is refused as an alias too, and creates no file;
  - an open database that was deleted or replaced by another file (a restored backup) is
    never taken for the new file: opening the path is refused as an alias until the
    old connection is closed.
- **A database created under a spelling the volume does not store** (for example NFD on
  a volume that stores NFC): a creator's path keeps the spelling it typed. A later open
  in the same process under the stored spelling joins the same host or is refused
  ("database alias" or "Incompatible Direct engine settings"); it never gets a second
  host. Other processes are refused next to it like any other.
- **Renaming an open database inside its folder** keeps other processes out. **Moving an
  open database into another directory is unsupported**: the new directory has its own
  lock file, which nobody holds, so other processes are not kept out of it.
- **Renaming, moving or replacing the folder of an open database** (or deleting its
  `.litedb-admission`) takes the held lock file away from that path. Until the database
  is closed, this process opens no other database of a folder that is now at the old
  path: `Database admission refused: macOS FAT/exFAT: one writer per folder: this directory, or its lock file, was renamed, moved or replaced while this process had a database of it open; close that database first.`
- **The refusal names the rule.** Every refusal of these volumes names it, followed by the
  specific conflict. When another process holds the folder:
  `Database admission refused: another process holds incompatible Direct/Shared access. macOS FAT/exFAT: one writer per folder; another process has a database in this directory open.`
  followed by the lock detail. When this process has a Shared database open in that
  folder: `Database admission refused: macOS FAT/exFAT: one writer per folder: this process has another database of this directory open in Shared mode.`
- A process that is refused while it creates a new database leaves that database's
  file empty. The next writer initializes it.
- Linux and Windows FAT and exFAT keep per-file admission (file IDs), and so does every
  other volume.
- If a Shared database is created under one spelling and the volume stores the name
  under another, its peers are refused as "a different canonical path". This
  fails closed, and it was not seen with the macOS 26 and macOS 15 images.
- One-file (ABI-2) Shared is not available on FAT and exFAT: it is off by default there,
  and an explicit `SharedOneFile=true` is refused ("requires qualified coherent local
  storage") before any file ID is compared. Shared on these volumes is the legacy
  protocol, so no Shared coordination there depends on a file ID.

## macOS: read-only volumes

macOS keeps native admission in a lock file next to the database. A volume that is
mounted read-only, such as a `.dmg` image with a prebuilt database, cannot get one.
`ReadOnly=true` in Direct mode works there without it, whatever the rights of the file
say: the mount keeps every writer out, and LiteDB takes a read lock on the database
file itself. Several processes can read at once. The same
holds for a file without write bits in a directory that is not writable. Limits:

- Shared mode with `ReadOnly=true` still needs a `<database>-lock` file in the image
  ([migration guide](migration-v6.md#unix-read-only-shared)).
- On a FAT or exFAT image one process opens one database of a folder at a time.
- Do not remount the volume writable while a database on it is open.

## The opt-in

`Admission=unsafe-shared-storage` in the connection string, or
`EngineSettings.Admission = AdmissionMode.UnsafeSharedStorage`, opens network,
virtual and unknown storage the way LiteDB 5.0.21 did. It is unsafe when more
than one process, host or VM writes the file:

- **In one process**, Direct connections that open the file through the same
  path share one engine (the Direct process host), one transaction monitor and
  one commit group, so they cannot corrupt each other. Two spellings of one
  file (a case variant on a case-insensitive share, two mounts of one export)
  are two engines, as in LiteDB 5. Direct and Shared connections to one path refuse
  each other, whichever opens first, as they do on local storage. The same holds
  on platforms without native lock support.
- **Across processes, hosts and VMs**, nothing keeps a second writer out beyond
  the runtime's best-effort file-sharing locks (Windows share modes; a shared
  `flock` on Linux and macOS, which does not exclude another writer). Two
  writers can corrupt the database.
- A warning is written once per process and file, with the path, the storage
  class, the file system and the reason (`network`, `virtual`, `unknown`,
  `ignored-locks`, `unsupported-locks` or `platform`), in two places:
  - `System.Diagnostics.Trace.TraceWarning`: every configured trace listener,
    for example `Trace.Listeners.Add(new ConsoleTraceListener())`, or the
    debugger output through the default listener. This also works under Native
    AOT.
  - Event 1 (`OpenedWithoutAdmission`, Warning) of the `LiteDB.Admission` event
    source, for `dotnet-trace`, `EventListener` and other EventSource
    consumers. Native AOT turns EventSource off by default; set
    `<EventSourceSupport>true</EventSourceSupport>` to keep it.

  Listeners run on the opening thread, outside every admission lock: they may
  open and close databases themselves.
- `$database.nativeAdmission` is `off`, and `nativeAdmissionOff` gives the
  reason, for example `unsafe-shared-storage: network storage (nfs4), network`.
- Legacy Shared keeps its named mutex and `-lock` file; do not count on them
  across hosts or VMs either. On Linux NFS every account needs write access to `-lock`. Shared one-file (`Shared One File=true`) is refused even
  with the opt-in: its memory-mapped coordination needs one kernel.
- Checkpoint modes 2 and 1 (experimental, D-03) are refused under the opt-in: they
  rely on write ordering that such storage does not guarantee.
- On local storage the opt-in changes nothing: a connection with it shares the
  engine of a connection without it. Off local storage a connection without it
  is refused, also while an opted-in connection of the same process is open.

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
- RAM disks without path names: [WindowsRamDisk_Tests](../LiteDB.Tests/Engine/WindowsRamDisk_Tests.cs)
  through a test hook. A real ImDisk drive was tried by hand on a hosted runner.
- Read-only disk images (APFS, HFS+, exFAT, FAT32) on macOS:
  [MacReadOnlyVolume_Tests](../LiteDB.Tests/Engine/MacReadOnlyVolume_Tests.cs).
- Refusal and opt-in: [DirectHostSafety_Tests](../LiteDB.Tests/Engine/DirectHostSafety_Tests.cs),
  [UnsafeSharedStorage_Tests](../LiteDB.Tests/Engine/UnsafeSharedStorage_Tests.cs).
- Accounts without a directory for named mutexes (a numeric user, `www-data`, a read-only
  root file system) in the official .NET 8 runtime image, Direct create, checkpoint, rebuild and reopen:
  `.github/scripts/direct-container-accounts.sh` (CI `storage-matrix` job, Linux).
- Real mounts across processes (CI `storage-matrix` job, each session listed in
  the job summary): exFAT, vfat and `ntfs-3g` (`fuseblk`, over another mount) loop images (with a
  rebuild), bindfs default and lock-forwarding mounts (Direct and Shared trial
  locks), loopback NFS, a Windows `New-SmbShare` UNC path and macOS exFAT and FAT32
  disk images: [RealStorageAdmission_Tests](../LiteDB.Tests/Engine/RealStorageAdmission_Tests.cs).
  On the macOS images (hosted macOS 26 in CI, also macOS 15 in the fork runs that
  produced the fifth-round evidence): two writers of one folder are refused, for one
  database and for two; read-only openers coexist; one process writes two databases of a
  folder; every spelling of an open database (NFC and NFD, also from a process with
  invariant globalization, another case), a renamed one and one that grew after its
  creation are refused; in one process a renamed or moved open database (also into another
  folder, also to the other normalization) is refused as an alias under its new and its
  old name, and the old name creates no file; a database that was deleted or replaced
  while open is not taken for the file now at its path; a folder that took the name of a
  renamed one, or whose lock file was replaced, is not joined; two processes
  creating one database, or two databases, admit one; a Shared database admits its
  peers and refuses other databases of its folder; and a rebuild (Direct and Shared)
  keeps the folder. Every refusal must name the rule, and must not be a busy, retry or
  timeout refusal:
  [MacFatAdmission_Tests](../LiteDB.Tests/Engine/MacFatAdmission_Tests.cs).
- 32-bit ARM (CI `storage-linux-arm32` job, arm32v7 containers under QEMU, glibc
  and musl): the fstat fields against the `stat` command
  ([NativeStatLayout_Tests](../LiteDB.Tests/Internals/NativeStatLayout_Tests.cs)),
  classification, the opt-in and (glibc) the cross-process native test above;
  the admission byte in the kernel's `/proc/locks` while an arm32 process holds
  the file, a second arm32 process refused next to it, read-only arm32 and x64
  processes next to an arm32 read-only holder (D-24) with a writer refused, and
  x64 and arm32 processes refusing each other's opens in both directions. On musl
  these process steps are all that runs (each .NET process starts in about 20 s
  under QEMU, the cross-process test's bound for one child): the rebuild rekey and
  the in-process join are covered on glibc only. Its `abi-less` leg runs a real Ubuntu 18.04 (glibc 2.27) process:
  it opens with one warning, takes no lock and creates no `.litedb-admission`.
