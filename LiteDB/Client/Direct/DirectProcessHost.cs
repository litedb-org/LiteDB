using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using LiteDB.Utils;

namespace LiteDB.Client.Direct
{
    // The registry pays only at open/dispose/maintenance. Engine facades share
    // storage fields, with a transaction-monitor owner view fixed at construction.
    internal sealed class DirectProcessHost
    {
        // A published host owns the storage core until its final release removes the
        // entry. A strong registry root is required while an abandoned facade's
        // finalizer is pending; a weak target could disappear while its streams remain
        // open and let Attach construct a second core for the same physical file.
        // Nothing reachable from a host may root a facade: its ReadTransform is held
        // weakly (DirectReadTransform), so abandoned facades still reach their finalizer.
        // Native admission retains this entry across inode replacement. Keying by
        // its changing physical identity would hide the live host during rebuild.
        private static readonly Dictionary<NativeAdmission.Entry, DirectProcessHost> Hosts =
            new Dictionary<NativeAdmission.Entry, DirectProcessHost>();
        private static readonly Dictionary<NativeAdmission.Entry, Thread> Opening = new Dictionary<NativeAdmission.Entry, Thread>();
        private static readonly object Gate = new object();
        private readonly object _lifecycle = new object();
        private Thread _closingThread;
        private NativeAdmission _admission;
        internal readonly EngineSettings Settings;
        internal readonly LiteEngine Engine;
        private int _references;
        // Admitted non-final releases whose owner cleanup has not finished yet. They still
        // count in _references, so no other release can become final before they complete.
        private int _releasing;
        private bool _closed, _maintaining;
        private readonly NativeAdmission.Entry _registryKey;

        private DirectProcessHost(EngineSettings settings, NativeAdmission admission)
        {
            // The rule that keeps writers of two processes apart: a host runs only on an admission of its own
            // strength, confirmed under the registry gate (Attach). Checked again where the storage is opened.
            if (!admission.Admits(settings.ReadOnly))
                throw new IOException("Database admission refused: the open holds no admission of its own strength; retry opening.");
            Settings = settings;
            Settings.ReadTransform = DirectReadTransform.Wrap(settings.ReadTransform);
            _admission = admission;
            _registryKey = admission.RegistryKey;
            Settings.BypassDirectHost = true;
            // An unlocked entry (D-23) still shares this host; $database reports why it holds no native admission.
            Settings.NativeAdmitted = !admission.Unlocked;
            Settings.NativeAdmissionOff = admission.OffReason;
            Engine = new LiteEngine(Settings);
        }

        private static NativeAdmission OpenAdmission(EngineSettings settings, bool create, string platform)
        {
            if (platform != null) return NativeAdmission.OpenPlatformUnlocked(settings, platform);
#if NET8_0_OR_GREATER
            return Shared.SharedExclusiveRequest.Run(settings, _ => NativeAdmission.Open(settings, shared: false, normalized: true, create: create, allowUnqualified: true));
#else
            return NativeAdmission.Open(settings, shared: false, normalized: true, create: create, allowUnqualified: true);
#endif
        }

        /// <summary>
        /// Attaches to this process's host for the file, or creates it. Every file database gets a host, also
        /// without native admission (opted-in storage, a platform without the native lock ABI; D-23): facades of
        /// this process then still share one storage core, transaction monitor and commit group.
        /// </summary>
        internal static DirectProcessHost Attach(EngineSettings settings)
        {
#if DEBUG || TESTING
            OwnershipAssertions.RequireNotHeld(Gate, "Path admission must precede the host registry.");
#endif
            var platform = NativeAdmission.PlatformFailure(settings.Filename);
            IDisposable path = null;
            if (platform != null)
            {
                // No native call: the full path keys the host, and no path fence can be taken.
                settings.Filename = Path.GetFullPath(settings.Filename);
                platform = NativeAdmission.RequirePlatformStorage(settings, platform);
            }
            else
            {
                NativeAdmission.Normalize(settings);
#if NET8_0_OR_GREATER
                // Wait for this process's idle Shared close before any gate or path fence.
                Shared.SharedParticipantRegistry.ReleaseIdleBeforeExclusive(settings);
#endif
                // Existing files are fenced by native admission. Only creation needs the path fence,
                // acquired BEFORE local gates (replacement uses that order). Refused storage creates nothing.
                if (!File.Exists(settings.Filename))
                {
                    NativeAdmission.QualifyCreation(settings);
                    path = NativeAdmission.EnterPath(settings.Filename);
                }
            }
            DirectProcessHost host;
            using (path) host = Attach(settings, platform, create: path != null);
            NativeAdmission.ReportUnsafeStorage(host._registryKey);
            return host;
        }

        private static DirectProcessHost Attach(EngineSettings settings, string platform, bool create)
        {
            while (true)
            {
                DirectProcessHost waiting = null;
                NativeAdmission.Entry openingKey = null;
                var stale = false;
                // The admission is taken before the registry gate: when another process refuses it and
                // only lingers on the database (Shared linger), the exclusive request waits for it to leave,
                // bounded, and must not hold the process-wide host registry while it does. So it can be the
                // admission of a host that closes, or fails, before this open gets the gate: under the gate it
                // only finds that host, and a new host needs it confirmed (Admits).
                var admission = OpenAdmission(settings, create, platform);
#if DEBUG || TESTING
                BeforeHostRegistry?.Invoke(settings.Filename);
#endif
                using (UninterruptedLock.Enter(Gate))
                {
                    try
                    {
                        if (Hosts.TryGetValue(admission.RegistryKey, out var host))
                        {
                            if (host._closed)
                            {
                                if (host._closingThread == Thread.CurrentThread)
                                    throw new InvalidOperationException("The Direct host is closing. Retry after Dispose returns.");
                                waiting = host;
                            }
                            else
                            {
                                if (host._maintaining)
                                {
                                    Utils.Reachability.Sometimes("refusal:direct-attach-during-maintenance");
                                    throw new InvalidOperationException("The Direct host is performing maintenance. Retry when it finishes.");
                                }
                                admission.EnsureValid();
                                host.Engine.ValidateHost();
                                DirectHostSettings.RequireCompatible(host.Settings, settings, host.Engine.Pragma(Pragmas.COLLATION).AsString,
                                    legacyScan: !host.Engine.IndexesOrdered);
                                host._references++;
                                return host;
                            }
                        }
                        else if (Opening.TryGetValue(admission.RegistryKey, out var opener))
                        {
                            if (opener == Thread.CurrentThread)
                                throw new InvalidOperationException("Recursive opening of a Direct host is unsupported.");
                            // Wait releases the registry gate. The retained admission
                            // keeps the physical entry stable until we retry.
#if DEBUG || TESTING
                            BeforeHostWait?.Invoke(settings.Filename);
#endif
                            UninterruptedLock.WaitOn(Gate);
                        }
                        else if (!admission.Admits(settings.ReadOnly))
                        {
                            // The host whose entry this is closed since. Take a new admission.
                            stale = true;
                        }
                        else
                        {
                            openingKey = admission.RegistryKey;
                            Opening.Add(openingKey, Thread.CurrentThread);
                        }
                    }
                    finally
                    {
                        if (openingKey == null) admission.Dispose();
                    }
                }
                if (openingKey != null)
                {
                    try
                    {
                        // Recovery/upgrade may open a replacement host. Never hold
                        // the global registry across storage, path admission or callbacks.
#if DEBUG || TESTING
                        BeforeHostConstruction?.Invoke(settings.Filename);
#endif
                        var host = new DirectProcessHost(settings, admission);
                        using (UninterruptedLock.Enter(Gate))
                        {
                            host._references = 1;
                            Hosts.Add(openingKey, host);
                        }
                        admission = null;
                        return host;
                    }
                    finally
                    {
                        try { admission?.Dispose(); }
                        finally
                        {
                            using (UninterruptedLock.Enter(Gate))
                            {
                                Opening.Remove(openingKey);
                                Monitor.PulseAll(Gate);
                            }
                        }
                    }
                }
                // Holds nothing: an interrupt may end this wait.
                if (waiting != null) lock (waiting._lifecycle) { }
                // The entry lives on while other opens hold it. They only need the gate to build or give up.
                if (stale) Thread.Sleep(1);
            }
        }

        internal void Release(TransactionMonitor owner) => this.Release(owner, null);

        /// <summary>
        /// Releases one facade, exactly once. An interrupt never ends it: a reference that stays behind
        /// keeps the file open, and other processes out, until a garbage collection finds the facade.
        /// </summary>
        internal void Release(DirectFacadeLifetime facade) => this.Release(null, facade);

        private void Release(TransactionMonitor owner, DirectFacadeLifetime facade)
        {
            // A sole facade closes immediately. Otherwise reserve the release under the gate,
            // run the owner's rollback WITHOUT the lifecycle monitor (a log callback may hold
            // the header and dispose a sibling), and elect the final closer atomically once
            // the last reserved cleanup completes. Final teardown therefore never runs inside
            // an outer facade's rollback callback, which still holds its reservation.
            using var reports = CloseReports.Defer();
            using (UninterruptedLock.Enter(_lifecycle))
            {
                bool final;
                // Only here: a rebuild replaces the owner of its facade while it holds this monitor.
                if (facade != null) owner = facade.Owner;
                using (UninterruptedLock.Enter(Gate))
                {
                    if (facade != null) facade.Released = true;
                    if (_closed) return;
                    final = _references == 1 && _releasing == 0;
                    if (final)
                    {
                        _closed = true;
                        _closingThread = Thread.CurrentThread;
                    }
                    else
                    {
                        _releasing++;
                    }
                }
                if (final)
                {
                    // From a callback of this thread's own maintenance, which still uses the files: the locks stay until
                    // it ends, or the next owner's commits would be overwritten.
                    if (_maintaining) (_closeAfterMaintenance, _nestedOwner) = (true, owner);
                    else this.CloseFinal(owner);
                    return;
                }
            }
            try
            {
                owner?.DisposeOwner();
            }
            catch (Exception error)
            {
                Engine.StopHost(error);
                throw;
            }
            finally
            {
                this.CompleteRelease();
            }
        }

        // Runs after the cleanup of a non-final release, whether that failed or not.
        private void CompleteRelease()
        {
#if DEBUG || TESTING
            BeforeReleaseCompletion?.Invoke(Settings.Filename);
#endif
            using (UninterruptedLock.Enter(_lifecycle))
            {
                bool final;
                using (UninterruptedLock.Enter(Gate))
                {
                    --_releasing;
                    --_references;
                    final = _references == 0 && !_closed;
                    if (final)
                    {
                        _closed = true;
                        _closingThread = Thread.CurrentThread;
                    }
                }
                if (final) this.CloseFinal(null, counted: false);
            }
        }

        // Called with the lifecycle monitor held after this thread set _closed.
        private void CloseFinal(TransactionMonitor owner, bool counted = true)
        {
            try
            {
                try
                {
                    owner?.CloseOwner();
                }
                catch (Exception error)
                {
                    Engine.StopHost(error);
                    throw;
                }
                finally
                {
#if DEBUG || TESTING
                    BeforeFinalClose?.Invoke(Settings.Filename);
#endif
                    Engine.Dispose();
                }
            }
            finally
            {
                using (UninterruptedLock.Enter(Gate))
                {
                    if (counted) --_references;
                    try { _admission.Dispose(); }
                    finally
                    {
                        _admission = null;
                        Hosts.Remove(_registryKey);
                    }
                }
            }
        }

        // The last facade's Dispose came from a callback of the maintenance. Under the lifecycle monitor.
        private volatile bool _closeAfterMaintenance;
        private TransactionMonitor _nestedOwner;

        /// <summary>This thread runs the maintenance, or closes this host.</summary>
        internal bool MaintainedHere => Monitor.IsEntered(_lifecycle);

        /// <summary>
        /// For a further Dispose of the last facade, from another thread: it returns when the files are released, which
        /// a Dispose inside the maintenance left to the end of that. Not in a callback of a stream, which that can need.
        /// A callback of the maintenance that waits for such a Dispose waits for itself.
        /// </summary>
        internal void WaitForNestedClose()
        {
            if (_closeAfterMaintenance) using (UninterruptedLock.Enter(_lifecycle)) { }
        }

        /// <summary>Inside maintenance, which keeps every other thread's final release out.</summary>
        internal void RequireOpen()
        {
            if (_closed) throw LiteException.EngineDisposed();
        }

        /// <summary>
        /// Inside maintenance, before a rebuild and before the core opens its files again: the file at the path
        /// is the one this process holds its locks on. It is not after a move, a delete or a replacement from
        /// outside, or when the locks could not be moved to the rebuilt file.
        /// </summary>
        internal void RequireAdmittedFile()
        {
            this.RequireOpen();
            _admission.EnsureValid();
            if (!_admission.HoldsFileAtPath()) throw _admission.FileReplaced("Direct");
        }

        /// <summary>
        /// The Dispose of this facade begins: no maintenance call of it starts any more, and a Rebuild that waits for
        /// its transactions is refused, because <see cref="Release(DirectFacadeLifetime)"/> waits for that call.
        /// </summary>
        internal void BeginDispose(DirectFacadeLifetime facade)
        {
            using (UninterruptedLock.Enter(Gate))
            {
                if (facade != null) facade.Ending = true;
                // Only the last facade maintains, so the call is one of this facade.
                if (_maintaining && facade?.Released != true) Engine.RefuseExclusiveWait(true);
            }
        }

        /// <summary>
        /// Run <paramref name="action"/> with the files to itself: only for the last facade, and only while
        /// <paramref name="facade"/>, whose call this is, still holds its reference. A Dispose can overtake
        /// the call; the reference that is left is then another database's, whose engine this would close.
        /// </summary>
        internal T Maintain<T>(Func<T> action, DirectFacadeLifetime facade = null)
        {
#if DEBUG || TESTING
            BeforeMaintenance?.Invoke(Settings.Filename);
            OwnershipAssertions.RequireNotHeld(Gate, "Maintenance path admission must precede the host registry.");
            OwnershipAssertions.RequireNotHeld(_lifecycle, "Maintenance path admission must precede lifecycle admission.");
#endif
            // A Dispose from a callback inside the work leaves the final close to this thread, under these locks.
            using var reports = CloseReports.Defer();
            using var path = NativeAdmission.EnterPathIfSupported(Settings.Filename);
            lock (_lifecycle)
            {
                using (UninterruptedLock.Enter(Gate))
                {
                    if (_closed || facade?.Released == true || facade?.Ending == true) throw LiteException.EngineDisposed();
                    if (_references != 1) throw new InvalidOperationException("Close other Direct facades before checkpointing or replacing database files.");
                    if (_maintaining) throw new InvalidOperationException("Recursive Direct maintenance is unsupported.");
                    Engine.RefuseExclusiveWait(false);
                    _maintaining = true;
                }
                try
                {
                    var result = action();
#if DEBUG || TESTING
                    BeforeMaintenanceRelease?.Invoke(Settings.Filename);
#endif
                    return result;
                }
                finally
                {
                    using (UninterruptedLock.Enter(Gate))
                    {
                        _maintaining = false;
                    }
                    if (_closeAfterMaintenance) this.CloseFinal(_nestedOwner);
                }
            }
        }

#if DEBUG || TESTING
        /// <summary>After an open took its admission and before it enters the host registry.</summary>
        internal static Action<string> BeforeHostRegistry;
        internal static Action<string> BeforeHostConstruction;
        internal static Action<string> BeforeHostWait;
        internal static Action<string> BeforeFinalClose;
        internal static Action<string> BeforeMaintenance;
        internal static Action<string> BeforeMaintenanceRelease;
        internal static Action<string> BeforeReleaseCompletion;
#endif
    }
}
