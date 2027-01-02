#if NET8_0_OR_GREATER
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Threading;
using LiteDB.Engine;
using LiteDB.Utils;

namespace LiteDB.Client.Shared
{
    // Bootstrap mutex is independent of writer tenure. A live peer can claim its
    // slot and publish a request before it waits for the main writer mutex.
    internal sealed class SharedMemoryAuthority : IDisposable
    {
        internal readonly SharedRangeLocks Locks;
        internal SharedMemoryMap Map { get; private set; }
        internal SharedMemoryEnvelope Header { get; private set; }
        internal int Slot { get; private set; } = -1;
        internal SharedWriterRequests Requests { get; private set; }
        internal readonly Guid Incarnation = Guid.NewGuid();
        internal long Block => SharedMemoryLayout.Blocks + (long)Slot * Header.Stride;
        private FileStream _file;
        private IDisposable _binding;
        private bool _disposed;
        // One limit for the way to the writer at open. An attach spends it on its request's turn,
        // the turnstile and main together, each wait getting only what the earlier ones left.
        internal const string WriterBusy = "another connection holds the writer, with an open transaction or one long write. " +
            "Complete it sooner, or raise the pragma.";
        private readonly SharedOpenWait _wait;
        private readonly System.Diagnostics.Stopwatch _validating = new System.Diagnostics.Stopwatch();
        // Passed to the request as its cancellation: it is asked at every turn of the request's
        // waits, and refuses the attach as the wait for main would, so the request retires its ticket.
        private bool RefuseExpiredValidation()
        {
            if (_validating.Elapsed >= SharedOpenWait.Short && _validating.Elapsed >= _wait.Limit) throw _wait.Refused(WriterBusy);
            return false;
        }

        /// <summary>
        /// Own main for this open's storage validation, queued at the turnstile: a short try, which is
        /// all that a free writer needs, then for what is left of the limit.
        /// </summary>
        internal void EnterMain(SharedMainMutex main, Mutex turn, out bool abandoned)
        {
            _validating.Start();
            if (main.TryEnterQueued(turn, SharedOpenWait.Short, out abandoned)) return;
            var left = _wait.Limit - _validating.Elapsed;
            if (left <= TimeSpan.Zero || !main.TryEnterQueued(turn, left, out abandoned)) throw _wait.Refused(WriterBusy);
        }
        internal static string PathFor(string path)
        {
#if DEBUG || TESTING
            if (CoordinationPath != null)
            {
                Reachability.FaultPoint("CoordinationPath");
                return CoordinationPath(path);
            }
#endif
            return path + "-shm";
        }
#if DEBUG || TESTING
        /// <summary>Process-wide: this process reaches a different coordination file, as a per-namespace bind mount of <c>-shm</c> would.</summary>
        internal static Func<string, string> CoordinationPath;
        [ThreadStatic] internal static Action<string> BootstrapStage;
        [ThreadStatic] internal static Func<FileStream, long, int> AllocateFile;
        [ThreadStatic] internal static Func<FileStream, long, SharedMemoryMap> MapFile;
        internal static int BootstrapReuseCount;
        internal static int BootstrapResetCount;
#endif

        private SharedMemoryAuthority(string path, string database, SharedOpenWait wait) { _wait = wait; Locks = new SharedRangeLocks(path, database); }

        /// <summary>
        /// Linger: an idle participant holds no reader, tenure or core, and never opens storage once
        /// its files changed, so it does not hold the coordination binding (another process may then
        /// coordinate through a replaced <c>-shm</c>). It binds again before it is used or before an
        /// idle close opens storage.
        /// </summary>
        internal void ReleaseBinding() => Interlocked.Exchange(ref _binding, null)?.Dispose();

        /// <summary>Bind again (claim, then probe); throws the split refusal. A no-op while bound.</summary>
        internal void Rebind(string identity)
        {
            if (Volatile.Read(ref _binding) != null) return;
            var binding = NativeAdmission.BindCoordination(identity, Locks.Identity);
            if (Interlocked.CompareExchange(ref _binding, binding, null) != null) binding.Dispose();
        }
        // The authorities a first opener found for this path: a reset retires their wake names.
        private readonly List<Guid> _retired = new List<Guid>();

        internal static SharedMemoryAuthority Open(EngineSettings settings, string identity, Action validateStorage) =>
            Open(settings, identity, _ => validateStorage());

        internal static SharedMemoryAuthority Open(EngineSettings settings, string identity, Action<SharedMemoryAuthority> validateStorage)
        {
            RebuildRecovery.EnsureAvailable(settings);
            RequirePlatform(settings.Filename);
            var path = PathFor(settings.Filename);
            // Before creating or locking anything: a separately mounted sidecar is a split.
            SharedSidecarMounts.Require(settings.Filename, path);
            using var bootstrap = SharedMutexFactory.Create(SharedMutexNameFactory.CreateUsingSha1(path) + ".Bootstrap");
            var held = false;
            // One wait for whoever opens, closes or rebuilds the database: at the bootstrap mutex, or
            // at DMS where that process has its named mutexes in another store.
            var wait = new SharedOpenWait(settings);
            SharedMemoryAuthority result = null;
            ExceptionDispatchInfo failure; // thrown after the catch block, see NestingGuard
            try
            {
                Stage("bootstrap-wait");
                while (!held)
                {
                    try { held = SharedNamedMutexWait.WaitOne(bootstrap, SharedOpenWait.Short); }
                    catch (AbandonedMutexException) { held = true; }
                    if (!held && wait.Expired())
                        throw wait.Refused("another process is opening, closing or rebuilding it and has not changed a file of the " +
                            "database in that time. Look for a LiteDB process that hangs or is suspended.");
                }
                RebuildRecovery.EnsureAvailable(settings);
                result = new SharedMemoryAuthority(path, settings.Filename, wait);
                Stage("created");
                result._file = new FileStream(DatabaseFileIdentity.Open(path, false, false, writable: true), FileAccess.ReadWrite);
                if (DatabaseFileIdentity.Read(result._file.SafeFileHandle) != result.Locks.Identity)
                    throw new IOException("Shared mapped file identity differs from liveness owner.");
                using (var verify = new DatabaseFileLock(path, false, false))
                    if (verify.Identity != result.Locks.Identity) throw new IOException("Shared pathname replaced during open.");
                // Before any DMS decision: sole DMS on this file proves nothing about a peer that
                // reaches the same data file through another coordination file.
                result._binding = NativeAdmission.BindCoordination(identity, result.Locks.Identity);
                var first = result.Locks.TryExclusiveDms();
                if (!first)
                {
                    Stage("dms-share-wait");
                    // Retiring needs exclusive DMS, so a retired or never-Ready map with another DMS
                    // holder is a holder on its way out (a killed closer whose descriptors are still
                    // closing, or a process it forked that has not exec'd) or, where that process has its
                    // named mutexes in another store, one that opens the database just now.
                    first = result.Locks.EnterDms(result.IsReady, notReady =>
                    {
                        if (notReady) Stage("not-ready-wait");
                        result.WaitForDms(path);
                    });
                }
                // Bootstrap plus sole DMS exclude every live participant. A killed
                // holder's teardown frees the mutex (robust, not always reported as
                // abandoned) and DMS before its WRITE descriptor closes: wait for the
                // lock itself, as MappedRebuildRecovery does; never infer its release.
                if (first) result.Locks.EnterWrite(wait: true);
                var old = result.ReadExisting(settings.Filename, identity, first, settings.SharedMutexNameStrategy);
                var requested = SharedMemoryEnvelope.Create(settings, identity);
                var reuse = old != null && first && SameDimensions(old, requested);
                if (first && !reuse)
                {
                    foreach (var authority in result._retired) SharedWakeSignal.Retire(authority);
#if DEBUG || TESTING
                    Interlocked.Increment(ref BootstrapResetCount);
#endif
                    result.Header = SharedMemoryEnvelope.Create(settings, identity);
                    // Invalidate both old envelopes before changing length. A killed
                    // resizer must not leave old valid length declarations behind.
                    var length = result._file.Length;
                    // Through the file, not a map: the blocks can be missing (a process that ended before it had
                    // allocated them), and on a full disk a write into a map would then end this process.
                    if (length != 0)
                        RandomAccess.Write(result._file.SafeFileHandle, new byte[Math.Min(length, 2 * SharedMemoryLayout.Page)], 0);
                    Stage("invalidated");
                    result._file.SetLength(result.Header.Size);
                    Allocate(result._file, result.Header.Size, path);
                    Stage("allocated");
                    result.Map = CreateMap(result._file, result.Header.Size, result.Header.Authority);
                    Stage("mapped");
                    result.Map.Zero(0, result.Header.Size);
                    result.Map.Store(SharedMemoryLayout.CommittedVersion, -1);
                    result.Map.Store(SharedMemoryLayout.FastAdmissionDisabled, 1);
                    result.Map.Store(SharedMemoryLayout.Control + 8, 1); // odd, not Ready
                    Stage("odd");
                    result.Map.Write(0, result.Header.Bytes);
                    Stage("envelope-a");
                    result.Map.Write(SharedMemoryLayout.Page, result.Header.Bytes);
                    Stage("envelope-b");
                    result.Map.PrepareWake();
                    Stage("before-storage");
                    validateStorage(result); // must open/recover independently under main
                    Stage("after-storage");
                    result.Map.Store(SharedMemoryLayout.Control + 8, 2);
                    Stage("before-ready");
                    result.Map.Store(SharedMemoryLayout.Control, 1);
                    Stage("ready");
                    Stage("before-dms-downgrade");
                    result.Locks.DowngradeDms();
                    Stage("downgraded");
                    result.Locks.ExitWrite();
                    Stage("write-released");
                }
                else
                {
                    result.Header = old ?? throw new IOException("Live Shared authority has no valid envelopes.");
                    result.Map = CreateMap(result._file, result.Header.Size, result.Header.Authority);
                    // A writer can die after making the publication sequence odd.
                    // The mapping remains attachable so a successor can take the
                    // named mutex + WRITE tenure, validate DB/WAL, and repair it.
                    if (!reuse && (result.Map.Load(SharedMemoryLayout.Control) != 1 ||
                        result.Map.Load(SharedMemoryLayout.Control + 8) == 0))
                        throw new IOException("Live Shared authority is not Ready.");
                    result.Map.PrepareWake();
                }
                if (first && reuse)
                {
#if DEBUG || TESTING
                    Interlocked.Increment(ref BootstrapReuseCount);
#endif
                    // Keep a deterministic interruption point before reuse validation;
                    // it performs no envelope write and leaves the authority retryable.
                    Stage("envelope-b");
                    Stage("before-storage");
                    validateStorage(result);
                    Stage("after-storage");
                    result.Map.Store(SharedMemoryLayout.Control + 8, 2);
                    Stage("before-ready");
                    result.Map.Store(SharedMemoryLayout.Control, 1);
                    Stage("ready");
                    Stage("before-dms-downgrade");
                    result.Locks.DowngradeDms();
                    Stage("downgraded");
                    result.Locks.ExitWrite();
                    Stage("write-released");
                }
                result.Claim();
                Stage("claimed");
                result.Requests = new SharedWriterRequests(result);
                bootstrap.ReleaseMutex();
                held = false;
                if (!first)
                {
                    result._validating.Start();
                    using (result.Requests.Enter(result.RefuseExpiredValidation))
                    { Stage("before-storage"); validateStorage(result); Stage("after-storage"); }
                }
                return result;
            }
            catch (Exception error) { result?.Dispose(); failure = ExceptionDispatchInfo.Capture(error); }
            finally { if (held) bootstrap.ReleaseMutex(); }
            failure.Throw();
            return null;
        }

        private void WaitForDms(string path)
        {
            if (_wait.Expired())
                throw _wait.Refused("another process still holds the coordination lock (DMS) on '" + path + "' and has not changed a file " +
                    "of the database in that time. Look for a LiteDB process that is hung or stopped while opening or closing " +
                    "this database, or a process it forked that has not exec'd.");
            Stage("not-ready-retry");
            Thread.Sleep(1);
        }

        // Control is stored Ready only after both envelopes and storage validation.
        private bool IsReady()
        {
            var length = _file.Length;
            if (length < SharedMemoryLayout.Blocks || length > SharedMemoryEnvelope.MaximumSize) return false;
            using var map = new SharedMemoryMap(_file, length, view: SharedMemoryLayout.Blocks);
            return map.Load(SharedMemoryLayout.Control) == 1 && map.Load(SharedMemoryLayout.Control + 8) != 0;
        }

        // With somebody attached every difference is refused. Alone, SharedMemoryEnvelope.Leftover decides.
        private SharedMemoryEnvelope ReadExisting(string path, string identity, bool first, SharedMutexNameStrategy strategy)
        {
            var length = _file.Length;
            if (length == 0) return null;
            if (!first && length > SharedMemoryEnvelope.MaximumSize) throw new IOException("Unsupported Shared map length.");
            var head = new byte[2 * SharedMemoryLayout.Page];
            using (var initial = new SharedMemoryMap(_file, length, view: Math.Min(length, head.Length)))
                initial.Read(0, (int)initial.Size).CopyTo(head, 0);
            if (first)
                return SharedMemoryEnvelope.Leftover(head, length, path, identity, strategy, PathFor(path), _retired);
            var a = SharedMemoryEnvelope.Copy(head, 0);
            var b = SharedMemoryEnvelope.Copy(head, SharedMemoryLayout.Page);
            if (SharedMemoryEnvelope.IsZero(a) || SharedMemoryEnvelope.IsZero(b))
                throw new IOException("Live Shared envelope is incomplete.");
            var valid = SharedMemoryEnvelope.Decode(a, path, identity, strategy);
            SharedMemoryEnvelope.Decode(b, path, identity, strategy);
            if (!a.SequenceEqual(b)) throw new IOException("Shared envelopes disagree.");
            if (length != valid.Size) throw new IOException("Shared map length disagrees with envelope.");
            return valid;
        }

        private static bool SameDimensions(SharedMemoryEnvelope existing, SharedMemoryEnvelope requested) =>
            existing.Size == requested.Size && existing.Processes == requested.Processes &&
            existing.Generations == requested.Generations && existing.Stride == requested.Stride;

        internal void Rekey(EngineSettings settings, string identity)
        {
            // Sole DMS + bootstrap + main + WRITE remain held throughout. Preserve
            // dimensions and counters; invalidating both envelopes makes death at
            // either envelope store an offline reset, never a live mixed authority.
            var dimensions = settings.Clone();
            dimensions.SharedMemorySize = Header.Size;
            dimensions.SharedProcessCapacity = Header.Processes;
            dimensions.SharedGenerationCapacity = Header.Generations;
            var next = SharedMemoryEnvelope.Create(dimensions, identity);
            var previous = Header.Authority;
            // Existing native handles remain usable after unlink. Retire while
            // the old identity is still recoverable, before either envelope goes.
            SharedWakeSignal.Retire(previous);
            Map.Zero(0, 2 * SharedMemoryLayout.Page);
            SharedMemoryMaintenance.Stage("rekey-invalidated");
            Header = next;
            Map.Write(0, Header.Bytes);
            SharedMemoryMaintenance.Stage("rekey-envelope-a");
            Map.Write(SharedMemoryLayout.Page, Header.Bytes);
            SharedMemoryMaintenance.Stage("rekey-envelope-b");
            Map.RekeyWake(previous, Header.Authority);
            if (Slot >= 0) Map.Write(Block + 32, Header.Authority.ToByteArray());
        }

        private void Claim()
        {
            // One deadline for the whole claim, which holds the bootstrap mutex: a slot whose
            // liveness byte stays held costs at most what is left of it, then the next slot.
            var claiming = System.Diagnostics.Stopwatch.StartNew();
            for (var slot = 0; slot < Header.Processes; slot++)
            {
                var left = SharedRangeLocks.ClaimWait - claiming.Elapsed;
                if (!Locks.TryClaim(slot, left > TimeSpan.Zero ? left : TimeSpan.Zero)) continue;
                Slot = slot;
                Map.Zero(Block, Header.Stride);
                Map.Write(Block + 16, Incarnation.ToByteArray());
                Map.Write(Block + 32, Header.Authority.ToByteArray());
                Map.Store(Block + 48, Environment.ProcessId);
                Map.Store(Block, 1); // Ready last
                return;
            }
            throw new IOException("Shared process capacity exhausted before storage execution.");
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try
            {
                Stage("before-close");
                if (Map != null && Slot >= 0) Map.Store(Block, 0);
                SharedMemoryFinalClose.Stage("slot-cleared");
            }
            finally
            {
                try { Map?.Dispose(); }
                finally { try { _file?.Dispose(); } finally { try { Locks.Dispose(); } finally { this.ReleaseBinding(); } } }
            }
            SharedMemoryFinalClose.Stage("dms-released");
            Stage("closed");
        }

        // Enable only platforms with complete hosted mapped-protocol qualification.
        internal static bool IsPlatformQualified =>
            (RuntimeInformation.IsOSPlatform(OSPlatform.Linux) &&
                (RuntimeInformation.ProcessArchitecture == Architecture.X64 ||
                 RuntimeInformation.ProcessArchitecture == Architecture.Arm64)) ||
            (RuntimeInformation.IsOSPlatform(OSPlatform.OSX) &&
                (RuntimeInformation.ProcessArchitecture == Architecture.X64 ||
                 RuntimeInformation.ProcessArchitecture == Architecture.Arm64)) ||
            (RuntimeInformation.IsOSPlatform(OSPlatform.Windows) &&
                RuntimeInformation.ProcessArchitecture == Architecture.X64);

        private static void RequirePlatform(string path)
        {
            if (!IsPlatformQualified)
                throw new PlatformNotSupportedException("ABI-2 Shared requires .NET 8 or later on qualified Linux x64/ARM64, Windows x64 or macOS x64/ARM64; other targets remain disabled pending hosted qualification.");
            var failure = SharedCoordinationPolicy.VolumeFailure(path);
            if (failure != null) throw new IOException("ABI-2 requires qualified coherent local storage: " + failure);
        }
        private static void Allocate(FileStream file, long length, string path)
        {
            int error;
#if DEBUG || TESTING
            if (AllocateFile != null)
            {
                Reachability.FaultPoint("AllocateFile");
                error = AllocateFile(file, length);
            }
            else error = SharedPlatformAllocation.Allocate(file, length);
#else
            error = SharedPlatformAllocation.Allocate(file, length);
#endif
            if (error == 0) return;
            // Nothing may look allocated that is not.
            try { file.SetLength(0); }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { }
            var full = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? error == 112 || error == 39 // ERROR_DISK_FULL, ERROR_HANDLE_DISK_FULL
                : error == 28 || error == (RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ? 69 : 122); // ENOSPC, EDQUOT
            throw new IOException("Shared allocation failed (native error " + error + "): " + (full
                ? "the disk is full. Shared mode needs " + length + " bytes for its coordination file '" + path + "'. Free some space, or open the " +
                    "database with 'Connection=Direct', or in every process with 'Shared One File=false'."
                : "no space could be reserved for '" + path + "'."));
        }
        private static SharedMemoryMap CreateMap(FileStream file, long size, Guid authority)
        {
#if DEBUG || TESTING
            if (MapFile != null)
            {
                Reachability.FaultPoint("MapFile");
                return MapFile(file, size);
            }
#endif
            return new SharedMemoryMap(file, size, authority);
        }
        [System.Diagnostics.Conditional("DEBUG"), System.Diagnostics.Conditional("TESTING")]
        private static void Stage(string stage)
        {
#if DEBUG || TESTING
            if (BootstrapStage != null)
            {
                Reachability.FaultPoint("BootstrapStage");
                BootstrapStage(stage);
            }
#endif
        }
    }
}
#endif
