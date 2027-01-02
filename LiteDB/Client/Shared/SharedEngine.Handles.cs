using System;
using System.Threading;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using LiteDB.Utils;

namespace LiteDB
{
    public partial class SharedEngine
    {
        private SharedHandleLease _handleLease;
        private EngineSettings _retainedCoreSettings;
        private long _handleTimeoutTicks = TimeSpan.TicksPerMinute;

        // Safe observations only: never read a dirty header to bootstrap admission.
        private TimeSpan SharedHandleTimeout
        {
            get
            {
#if NET8_0_OR_GREATER
                var table = (_readers as SharedMemoryReaders)?.Table;
                if (table != null) return table.HandleTimeout;
#endif
                return TimeSpan.FromTicks(Interlocked.Read(ref _handleTimeoutTicks));
            }
        }

        private void ObserveHandleTimeout(TimeSpan timeout)
        {
            Interlocked.Exchange(ref _handleTimeoutTicks, timeout.Ticks);
#if NET8_0_OR_GREATER
            var table = (_readers as SharedMemoryReaders)?.Table;
            if (table != null) table.HandleTimeout = timeout;
#endif
        }

        internal SharedHandleLease BeginHandle()
        {
            if (!NativeAdmission.IsFile(_settings))
                throw new NotSupportedException("Shared transaction handles require filename-backed storage without caller streams.");
            TransactionHolderContext.Validate();
            using var budget = new TransactionWaitBudget(SharedHandleTimeout, _mutexName);
            return this.Call(() =>
            {
                this.ThrowIfForeignLocalTransaction(writing: true);
                if (_transactionRunning && ReferenceEquals(_transactionThread, Thread.CurrentThread))
                    throw LiteException.SameThreadTransaction();
                // The handle needs a tenure of its own, and this one ends only after the read has returned.
                if (this.InRetainedRead())
                    throw new InvalidOperationException("Cannot begin a transaction handle from a callback of a result that keeps this connection's Shared ownership. Begin it after the read has returned.");
                this.ThrowIfCallerRetainsOwnership();
                var identity = TransactionLease.Handle(new object());
                SharedLocalTransactionOwner.Lease local = null;
                SharedMutexPin pin = null;
                var held = false;
                try
                {
                    local = (_localTransactions ?? _admission?.RegistryKey.HandleAdmissions)?.Enter(identity, SharedHandleTimeout);
                    // Reuse only an idle tenure. A live legacy reader/transaction is
                    // never converted into a handle's independent transaction.
                    var retained = _pin;
                    pin = retained?.IsIdle == true && this.TryEnterPin(retained) ? retained : this.StartPin();
                    var timeout = _engine.HandleTimeout;
                    this.ObserveHandleTimeout(timeout);
                    TransactionWaitBudget.Clamp(timeout);
                    var context = _engine.BeginHandleTransaction();
                    pin.BindHandle(identity);
                    pin.ToHold();
                    held = true;
                    return _handleLease = new SharedHandleLease(this, pin, identity, local, context);
                }
                catch (Exception error)
                {
                    if (pin != null) this.CloseAfter(error, pin, held);
                    local?.Dispose();
                    throw;
                }
            });
        }

        private EngineSettings RetainedCoreSettings()
        {
            var settings = _settings.Clone();
            var weak = new WeakReference(this, true);
            settings.ConversionWait = _conversionWait;
            settings.AutoRebuildAllowed = () => (weak.Target as SharedEngine)?._readers.OldestVersion().HasValue == false;
            if (_settings.ReadTransform != null)
            {
                var transform = new WeakReference<Func<string, BsonValue, BsonValue>>(_settings.ReadTransform);
                settings.ReadTransform = (collection, value) => transform.TryGetTarget(out var callback)
                    ? callback(collection, value) : throw new ObjectDisposedException(nameof(SharedEngine));
            }
#if NET8_0_OR_GREATER
            if (_readers is SharedMemoryReaders mapped)
            {
                var table = mapped.Table;
                settings.SharedMaintenance = () => table.Maintain(settings);
            }
#endif
            return _retainedCoreSettings = settings;
        }

        private void ObserveRebuiltSettings()
        {
            // The core settings intentionally contain no strong facade callback.
            // Rebuild mutates those settings even when rollback leaves a new file
            // live; publish them before the outer maintenance scope rekeys it.
            _settings.Password = _retainedCoreSettings.Password;
            _settings.Collation = _retainedCoreSettings.Collation;
        }

        // Holder infrastructure must not keep an abandoned facade (and callback
        // closures capturing its database) alive. Finalization schedules normal
        // cleanup; resurrection tracking keeps the callback available until it drains.
        private Func<bool> WeakPinWaiters()
        {
            var weak = new WeakReference(this, true);
            return () => (weak.Target as SharedEngine)?.HasMutexWaiters() ?? false;
        }

        private Action<SharedMutexPin, bool> WeakPinClose()
        {
            var weak = new WeakReference(this, true);
            return (pin, abandoned) => (weak.Target as SharedEngine)?.ClosePin(pin, abandoned);
        }

        // The pin's wait for main ends once this facade is disposed (phase 3). Weak as the
        // other pin callbacks: a collected facade counts as disposed (its finalizer queued Dispose).
        private Func<bool> WeakPinCancelled()
        {
            var weak = new WeakReference(this, true);
            return () => (weak.Target as SharedEngine)?.IsDisposed() ?? true;
        }

        // One logical lease over the existing facade core/participant. The OS
        // mutex stays on its holder; creator-thread death cannot abandon this lease.
        internal sealed class SharedHandleLease : IDisposable
        {
            private readonly SharedEngine _shared;
            private readonly SharedMutexPin _pin;
            private readonly TransactionLease _identity;
            private SharedLocalTransactionOwner.Lease _local;
            private IDisposable _frame;
            private int _depth;
            private int _released;
#if NET8_0_OR_GREATER
            private readonly long _tenure;
#endif
            internal readonly TransactionContext Context;
            /// <summary>What the last call of the connection failed with.</summary>
            internal SharedCallFailure CallFailure => _shared._callFailure;

            internal SharedHandleLease(SharedEngine shared, SharedMutexPin pin, TransactionLease identity,
                SharedLocalTransactionOwner.Lease local, TransactionContext context)
            {
                _shared = shared; _pin = pin; _identity = identity; _local = local; Context = context;
#if NET8_0_OR_GREATER
                _tenure = (shared._readers as SharedMemoryReaders)?.Table.WriterTenure ?? 0;
#endif
            }

            internal void Enter()
            {
                _shared.ThrowIfTeardownReentry();
                _depth = _shared.AdmittedDepth();
                if (!_pin.TryEnter(_identity))
                {
                    if (!_shared.InRetainedRead()) _pin.WaitReleased();
                    throw new InvalidOperationException("The Shared handle tenure ended.");
                }
                try
                {
                    _shared._admission?.EnsureValid();
                    using (UninterruptedLock.Enter(_shared._useLock))
                    {
                        _shared.AdmitLocked();
                        if (!ReferenceEquals(_shared._pin, _pin) || !ReferenceEquals(_shared._engine, Context.Engine))
                            throw new InvalidOperationException("Stale Shared handle generation.");
                    }
                    if (_shared._mappedWriterHeld)
                    {
                        _shared.ValidateMappedWriter();
#if NET8_0_OR_GREATER
                        if ((_shared._readers as SharedMemoryReaders)?.Table.WriterTenure != _tenure)
                            throw new InvalidOperationException("Stale mapped handle tenure.");
#endif
                    }
                    _frame = _shared.OwnershipFrame(_shared.CallRetains);
                }
                catch (Exception error)
                {
                    _shared.EndAdmissions(_depth);
                    using var waiting = _pin.BeginRelease(force: true);
                    _pin.Exit(false);
                    try { if (!_shared.InRetainedRead()) _pin.WaitReleased(); }
                    catch (Exception cleanup) { error.Attach("LiteDB.SharedHandleCleanup", cleanup); }
                    throw;
                }
            }

            internal void Exit()
            {
                try { _frame?.Dispose(); _frame = null; }
                finally
                {
                    _shared.EndAdmissions(_depth);
                    _shared.CloseDatabase(_pin);
                }
            }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _released, 1) != 0) return;
                if (ReferenceEquals(_shared._handleLease, this)) _shared._handleLease = null;
                // Detach logical identity before the final hold release, while
                // the completing operation still excludes a successor.
#if DEBUG || TESTING
                LiteDB.Utils.Reachability.FaultPoint("handle-before-release");
                EngineState.SimulateProcessCrash?.Invoke("handle-before-release");
#endif
                _pin.UnbindHandle(_identity);
                try { _shared.CloseDatabase(_pin, hold: true); }
                finally { Interlocked.Exchange(ref _local, null)?.Dispose(); }
#if DEBUG || TESTING
                LiteDB.Utils.Reachability.FaultPoint("handle-after-release");
                EngineState.SimulateProcessCrash?.Invoke("handle-after-release");
#endif
            }
        }
    }
}
