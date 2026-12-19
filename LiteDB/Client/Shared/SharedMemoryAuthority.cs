#if NET8_0_OR_GREATER
using System;
using System.IO;
using System.Linq;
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
        // One limit for storage validation at open. An attach spends it on its request's turn,
        // the turnstile and main together, each wait getting only what the earlier ones left.
        internal static readonly TimeSpan ValidationLimit = TimeSpan.FromSeconds(5);
        internal const string ValidationTimedOut = "Protected Shared storage validation timed out.";
        private long _validationDeadline;
        /// <summary>What is left of this open's validation limit (all of it before the attach starts).</summary>
        internal TimeSpan ValidationRemaining
        {
            get
            {
                if (_validationDeadline == 0) return ValidationLimit;
                var left = System.Diagnostics.Stopwatch.GetElapsedTime(System.Diagnostics.Stopwatch.GetTimestamp(), _validationDeadline);
                return left > TimeSpan.Zero ? left : TimeSpan.Zero;
            }
        }
        // Passed to the request as its cancellation: it is asked at every turn of the request's
        // waits, and refuses the attach as validation would, so the request retires its ticket.
        private bool RefuseExpiredValidation()
        {
            if (ValidationRemaining <= TimeSpan.Zero) throw new IOException(ValidationTimedOut);
            return false;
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
        // Opening precedes reading persisted pragmas: one default TIMEOUT covers
        // both DMS waits made under bootstrap.
        private static TimeSpan DmsBudget
        {
            get
            {
#if DEBUG || TESTING
                if (DmsWait.HasValue) return DmsWait.Value;
#endif
                return TimeSpan.FromSeconds(60);
            }
        }
#if DEBUG || TESTING
        [ThreadStatic] internal static TimeSpan? DmsWait;
        /// <summary>Process-wide: this process reaches a different coordination file, as a per-namespace bind mount of <c>-shm</c> would.</summary>
        internal static Func<string, string> CoordinationPath;
        [ThreadStatic] internal static Action<string> BootstrapStage;
        [ThreadStatic] internal static Func<FileStream, long, int> AllocateFile;
        [ThreadStatic] internal static Func<FileStream, long, SharedMemoryMap> MapFile;
        internal static int BootstrapReuseCount;
        internal static int BootstrapResetCount;
#endif

        private SharedMemoryAuthority(string path) { Locks = new SharedRangeLocks(path); }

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
        // A map this first opener resets without a reusable envelope: one left by a build with
        // other capabilities, or an interrupted publication of this build. Its wake name is retired.
        private Guid _otherBuildAuthority;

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
            SharedMemoryAuthority result = null;
            try
            {
                Stage("bootstrap-wait");
                try { held = SharedNamedMutexWait.WaitOne(bootstrap, TimeSpan.FromSeconds(5)); }
                catch (AbandonedMutexException) { held = true; }
                if (!held) throw new IOException("Shared bootstrap is busy.");
                RebuildRecovery.EnsureAvailable(settings);
                result = new SharedMemoryAuthority(path);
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
                    var budget = DmsBudget;
                    var waited = System.Diagnostics.Stopwatch.StartNew();
                    Stage("dms-share-wait");
                    var remaining = budget - waited.Elapsed;
                    result.Locks.ShareDms(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero);
                    // Retiring needs exclusive DMS, so a retired or never-Ready map
                    // with another DMS holder is a holder on its way out: a killed
                    // closer whose descriptors are still closing, or a process it
                    // forked that has not exec'd. Bootstrap is ours; once that
                    // holder leaves, open as the sole participant.
                    if (!result.IsReady())
                    {
                        Stage("not-ready-wait");
                        if (!result.WaitSole(waited, budget))
                            throw new IOException("Live Shared authority is not Ready: another process still holds the " +
                                "coordination lock (DMS) on '" + path + "'. Look for a LiteDB process that is hung or " +
                                "stopped while closing this database, or a process it forked that has not exec'd.");
                        first = true;
                    }
                }
                // Bootstrap plus sole DMS exclude every live participant. A killed
                // holder's teardown frees the mutex (robust, not always reported as
                // abandoned) and DMS before its WRITE descriptor closes: wait for the
                // lock itself, as MappedRebuildRecovery does; never infer its release.
                if (first) result.Locks.EnterWrite(abandonedOwner: true);
                var old = result.ReadExisting(settings.Filename, identity, first, settings.SharedMutexNameStrategy);
                var requested = SharedMemoryEnvelope.Create(settings, identity);
                var reuse = old != null && first && result.CanReuse(old, requested, identity, settings.Filename,
                    settings.SharedMutexNameStrategy);
                if (first && !reuse)
                {
                    if (old != null) SharedWakeSignal.Retire(old.Authority);
                    else if (result._otherBuildAuthority != Guid.Empty) SharedWakeSignal.Retire(result._otherBuildAuthority);
#if DEBUG || TESTING
                    Interlocked.Increment(ref BootstrapResetCount);
#endif
                    result.Header = SharedMemoryEnvelope.Create(settings, identity);
                    // Invalidate both old envelopes before changing length. A killed
                    // resizer must not leave old valid length declarations behind.
                    if (result._file.Length != 0)
                        using (var oldMap = new SharedMemoryMap(result._file, result._file.Length))
                            oldMap.Zero(0, Math.Min(oldMap.Size, 2 * SharedMemoryLayout.Page));
                    Stage("invalidated");
                    result._file.SetLength(result.Header.Size);
                    Allocate(result._file, result.Header.Size);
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
                    result._validationDeadline = System.Diagnostics.Stopwatch.GetTimestamp() +
                        (long)(ValidationLimit.TotalSeconds * System.Diagnostics.Stopwatch.Frequency);
                    using (result.Requests.Enter(result.RefuseExpiredValidation))
                    { Stage("before-storage"); validateStorage(result); Stage("after-storage"); }
                }
                return result;
            }
            catch { result?.Dispose(); throw; }
            finally { if (held) bootstrap.ReleaseMutex(); }
        }

        // Bootstrap is ours, so nobody new attaches while the holder leaves.
        // Returns false, keeping shared DMS, if it stays past the budget.
        private bool WaitSole(System.Diagnostics.Stopwatch elapsed, TimeSpan budget)
        {
            while (!Locks.TryExclusiveDms())
            {
                if (elapsed.Elapsed >= budget) return false;
                Stage("not-ready-retry");
                Thread.Sleep(1);
            }
            return true;
        }

        // Control is stored Ready only after both envelopes and storage validation.
        private bool IsReady()
        {
            var length = _file.Length;
            if (length < SharedMemoryLayout.Blocks || length > SharedMemoryEnvelope.MaximumSize) return false;
            using var map = new SharedMemoryMap(_file, length, view: SharedMemoryLayout.Blocks);
            return map.Load(SharedMemoryLayout.Control) == 1 && map.Load(SharedMemoryLayout.Control + 8) != 0;
        }

        private SharedMemoryEnvelope ReadExisting(string path, string identity, bool first, SharedMutexNameStrategy strategy)
        {
            var length = _file.Length;
            if (length == 0) return null;
            if (length > SharedMemoryEnvelope.MaximumSize) throw new IOException("Unsupported Shared map length.");
            using var initial = new SharedMemoryMap(_file, length);
            var count = (int)Math.Min(length, 2 * SharedMemoryLayout.Page);
            var bytes = initial.Read(0, count);
            if (SharedMemoryEnvelope.IsZero(bytes))
            {
                if (!first) throw new IOException("Live Shared authority is empty.");
                return null;
            }
            // Inspect the copies independently. A publication killed inside one copy leaves a
            // partial copy beside a zero or a complete one (see IsInterruptedPublication). As the
            // first opener nobody is attached: reset it and retire a complete copy's wake name.
            if (first && bytes.Length >= SharedMemoryLayout.Page + SharedMemoryLayout.EnvelopeBytes &&
                SharedMemoryEnvelope.IsInterruptedPublication(bytes.Take(SharedMemoryLayout.EnvelopeBytes).ToArray(),
                    bytes.Skip(SharedMemoryLayout.Page).Take(SharedMemoryLayout.EnvelopeBytes).ToArray(), path, strategy,
                    out var interrupted))
            {
                _otherBuildAuthority = interrupted;
                return null;
            }
            SharedMemoryEnvelope valid = null;
            var missing = false;
            foreach (var offset in new[] { 0, SharedMemoryLayout.Page })
            {
                if (bytes.Length < offset + SharedMemoryLayout.EnvelopeBytes)
                    throw new IOException("Partial Shared envelope: stop participants and remove the damaged ephemeral authority.");
                var candidate = bytes.Skip(offset).Take(SharedMemoryLayout.EnvelopeBytes).ToArray();
                // A map left by a build with other coordination capabilities: as the first opener
                // (bootstrap held, exclusive DMS) nobody of any build is attached, so reset it and
                // retire its wake name. A live one refuses in Decode, with that build named.
                if (first && SharedMemoryEnvelope.IsOtherBuild(candidate, path, strategy, out var otherBuild))
                {
                    _otherBuildAuthority = otherBuild;
                    return null;
                }
                if (SharedMemoryEnvelope.IsZero(candidate))
                {
                    if (!first) throw new IOException("Live Shared envelope is incomplete.");
                    missing = true;
                    continue;
                }
                var decoded = SharedMemoryEnvelope.DecodeForReuse(candidate, path, quiescent: first, strategy: strategy);
                if (!decoded.MatchesIdentity(identity) && !first)
                    throw new IOException("Shared coordination database identity/namespace mismatch.");
                if (valid != null && !valid.Bytes.SequenceEqual(decoded.Bytes)) throw new IOException("Shared envelopes disagree.");
                valid = decoded;
            }
            if (missing) return null;
            if (valid != null && length != valid.Size) throw new IOException("Shared map length disagrees with envelope.");
            return valid;
        }

        private bool CanReuse(SharedMemoryEnvelope existing, SharedMemoryEnvelope requested, string identity,
            string path, SharedMutexNameStrategy strategy)
        {
            if (!existing.HasValidChecksum() || !existing.MatchesIdentity(identity) || !existing.MatchesNamespace(path, strategy)) return false;
            if (existing.Size != requested.Size || existing.Processes != requested.Processes ||
                existing.Generations != requested.Generations || existing.Stride != requested.Stride)
                return false;
            return true;
        }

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
        private static void Allocate(FileStream file, long length)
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
            if (error != 0) throw new IOException("Shared allocation failed (native error " + error + ").");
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
