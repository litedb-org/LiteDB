using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using LiteDB.Utils;

using static LiteDB.Constants;

namespace LiteDB.Engine
{
    internal class EngineState
    {
        public volatile bool Disposed = false;
        private Exception _exception;
        private WriteFailure _writeFailure;
        private Exception _closeCheckpointFailure;

        // Close ownership: the managed thread id of the close that runs teardown (0 while open), whether
        // that teardown finished, and whether a close returned without waiting for it (the teardown then
        // keeps its empty WAL). Disposed alone means only that a close started.
        private int _closeOwner;
        private bool _closeFinished;
        private bool _closeReturnedEarly;
        private readonly object _closeGate = new object();

        /// <summary>A failure stopped this engine (<see cref="BeginStop"/>).</summary>
        internal bool Stopped => Volatile.Read(ref _exception) != null;

        /// <summary>
        /// A Dispose or a rebuild closes or closed this engine; no failure stopped it. Disposed is read first, because
        /// a stop records its failure before it marks the engine disposed.
        /// </summary>
        internal bool ClosedByDispose => this.Disposed && (!this.Stopped || _callsRefused);

        /// <summary>
        /// The engine is closed, or a Dispose or a failure has just begun to close it: it refuses every write
        /// from the first moment, while its transactions and files go one after the other.
        /// </summary>
        internal bool Closing => this.Disposed || this.Stopped;

        /// <summary>
        /// A Dispose closed the engine under the call that failed with <paramref name="ex"/>. The exception
        /// says only which file or service was gone first, so the caller gets the error of a closed engine
        /// (137), with this one inside. A failure on an open engine is never one of these.
        /// </summary>
        internal bool ClosedUnderCall(Exception ex) =>
            this.ClosedByDispose && !(ex is LiteException { ErrorCode: LiteException.ENGINE_DISPOSED }) && !ReferenceEquals(ex, this.Failure);

        /// <summary>
        /// What a call that failed with <paramref name="ex"/> before it had a transaction reports, or null for
        /// <paramref name="ex"/> itself. The caller reads this state once, before the services it uses: a rebuild
        /// may give the engine a new state meanwhile, which says nothing about the services that were closed.
        /// </summary>
        internal Exception ClosedCallError(Exception ex) =>
            ex is ObjectDisposedException && this.Failure is Exception failure ? failure : this.CutOffError(ex);

        /// <summary>A device sync of the data file or the log that failed when a rebuild closed this engine, or null.</summary>
        internal Exception FailedCloseSync { get; set; }

        /// <summary>The failure that stopped this engine, or null.</summary>
        internal Exception Failure => Volatile.Read(ref _exception);

        /// <summary>
        /// The write or sync failure recorded before the stop it caused; null when none, or when the
        /// engine stopped otherwise.
        /// </summary>
        internal WriteFailure WriteFailure => Volatile.Read(ref _writeFailure);

        /// <summary>
        /// This engine's disk service (set by LiteEngine.Open): a write or sync failure that reaches
        /// <see cref="Handle"/> or <see cref="StopAfter"/> is recorded through it. Null in unit tests.
        /// </summary>
        internal DiskService Disk { get; set; }

        /// <summary>
        /// A commit returned, and then <paramref name="failure"/> ended the checkpoint after it or stopped the
        /// engine: whether the commit may be lost. It is when the log or the data turned out damaged; and, for a
        /// transaction that <paramref name="changed"/> something, when another thread or a Dispose found that damage,
        /// when a sync failed or the storage may have dropped its cache before any sync covered the commit, or when
        /// the log goes with the stopped engine and no checkpoint had completed since the commit.
        /// </summary>
        internal bool CommitInDoubt(Exception failure, bool changed, long unsaved) => ShowsDamage(failure) ||
            (changed && (ShowsDamage(this.Failure) || ShowsDamage(this.CloseCheckpointFailure) ||
                (this.Disk != null && this.Disk.MayBeLost(unsaved) && (this.Disk.LogSyncFailed ||
                    MayDropCache(failure) || MayDropCache(this.Failure) || MayDropCache(this.WriteFailure?.Cause) ||
                    MayDropCache(this.CloseCheckpointFailure) || (this.Disk.LogIsVolatile && (this.Stopped || this.WriteFailure != null || this.CloseCheckpointFailure != null))))));

        /// <summary>For a commit in doubt: throw what put it there, or else <paramref name="seen"/>.</summary>
        internal void ThrowCommitInDoubt(Exception seen = null)
        {
            this.Disk.RequireNoWriteFailure();
            this.Disk.RequireNoLogSyncFailure();
            this.ThrowIfStopped();
            throw ClosedEngineFailure(this.CloseCheckpointFailure ?? seen);
        }

        /// <summary>What ended the last checkpoint of a Dispose, or null. Nothing comes after it, so it stops nothing.</summary>
        internal Exception CloseCheckpointFailure { get => Volatile.Read(ref _closeCheckpointFailure); set => Volatile.Write(ref _closeCheckpointFailure, value); }

        /// <summary>
        /// The failure, or the one that a stopped engine throws for it, is no failed operation but wrong content
        /// of a file: also what was synced before may be unreadable.
        /// </summary>
        internal static bool ShowsDamage(Exception failure)
        {
            for (var ex = failure; ex != null; ex = ex.InnerException)
            {
                if (ex is EndOfStreamException || ex is LiteException
                    { ErrorCode: LiteException.INVALID_DATAFILE_STATE or LiteException.CHECKSUM_MISMATCH }) return true;
            }
            return false;
        }

        /// <summary>
        /// The storage failed in a way that can cost what it had not stored: a system that stops a file system after an
        /// error, or loses its device, drops the cache, and then answers with one of many codes. So each I/O error counts,
        /// except those that refuse one operation: no space, quota, size or file handle left, a file that others hold,
        /// denied access, or a file that cannot be synced (<see cref="DiskService.IsDurableFlushUnsupported"/>). A
        /// caller's stream must report it as an IOException. The engine and .NET wrap one failure in another, so the
        /// whole chain is searched for these.
        /// </summary>
        private static bool MayDropCache(Exception failure)
        {
            var failed = false;
            for (var ex = failure; ex != null; ex = ex.InnerException)
            {
                if (DiskService.IsDurableFlushUnsupported(ex) || // also any denied access
                    (ex is IOException && RefusesOneOperation(ex.HResult & 0xffff))) return false;
                failed |= ex is IOException;
            }
            return failed;
        }

        private static bool RefusesOneOperation(int code) => Environment.OSVersion.Platform == PlatformID.Win32NT
            ? code is 4 or 32 or 33 or 39 or 112 or 223 or 1295 // open files, sharing, lock, disk full (2), size, quota
            : code is 11 or 35 or 23 or 24 or 27 or 28 or 69 or 122; // EAGAIN (Linux, macOS), ENFILE, EMFILE, EFBIG, ENOSPC, EDQUOT (macOS, Linux)

        /// <summary>What code and files of the caller threw inside this engine's operations.</summary>
        internal CallerFailures CallerFailures { get; }

        private readonly LiteEngine _engine; // can be null for unit tests
        private readonly EngineSettings _settings;
        private readonly long _sharedWriterTenure;

#if DEBUG || TESTING
        public Action<long, FileOrigin> BeforePageRead;
        public Action<string> CheckpointStage;
        public Action<string> CheckpointOutcome;
        public int? CheckpointDrainMilliseconds;

        // Test hook: how long a checkpoint waits for running transactions, instead of a few milliseconds.
        public int? CheckpointReaderWait;
        public Action<PageBuffer> SimulateDiskReadFail = null;
        public Action<PageBuffer> SimulateDiskWriteFail = null;

        // Test hook: a failed checkpoint stops the engine only after releasing its locks (the timing
        // before the stop moved inside the WAL writer), to reach defences behind that stop.
        public bool DeferCheckpointStop;

        // Test hook: runs after a failed WAL write released the writer, before the engine's teardown.
        public Action AfterFailedWalWrite;

        // Test hook: this engine's crash points (SimulateProcessCrash sees every engine's).
        public Action<string> AtCrashPoint;

        // Test hook: runs after the disk closed its streams, just before it deletes an empty WAL.
        public Action BeforeEmptyLogDelete;

        // Test hook: a close found another thread's close in progress and is about to wait for it.
        public Action WaitingForClose;

        // Test hook: runs when a close has refused all further writes, before it ends anything.
        public Action CloseBegun;
        internal Action<PageBuffer> SimulateDataWriteFail;
        internal static Action<string> SimulateProcessCrash;
        internal static Action<long> ObserveSortSpill;
        internal static Action<PageBuffer> ObserveCacheEviction;
#endif

        public EngineState(LiteEngine engine, EngineSettings settings)
        {
            _engine = engine;
            _settings = settings;
            _sharedWriterTenure = settings?.SharedWriterTenure ?? 0;
            (settings?.CoordinationSignals as IWriteAdmissionSignals)?.BindState(this, _sharedWriterTenure);
            this.CallerFailures = new CallerFailures(this);
#if DEBUG || TESTING
            CheckpointStage = settings?.CheckpointStage;
            CheckpointOutcome = settings?.CheckpointOutcome;
            CheckpointDrainMilliseconds = settings?.CheckpointDrainMilliseconds;
#endif
        }

        /// <summary>
        /// Run this engine's teardown once: only the first close (a normal close, or the close after a
        /// failure) runs it, and claiming it marks the engine disposed. A later close returns at once,
        /// or with <paramref name="waitForRunning"/> only after the running teardown finished, so that
        /// returning from Dispose means the files are released: a later opener of the same file must not
        /// overlap a teardown that still deletes the WAL by its path. The thread running the teardown (a
        /// callback inside it) never waits for itself, and neither does a callback of a caller data or log
        /// stream: LiteDB holds that stream's lock around it, and the teardown may take the same lock (the
        /// empty-WAL check, the invalid-state mark, the close checkpoint). Such a close returns at once, and
        /// the teardown then keeps a file WAL instead of deleting it by path (<see cref="DeleteEmptyLog"/>).
        /// A caller temp stream gets no exemption: the teardown never takes its lock.
        /// </summary>
        internal List<Exception> RunClose(Func<List<Exception>> teardown, bool waitForRunning)
        {
            var thread = Environment.CurrentManagedThreadId;
            var owner = Interlocked.CompareExchange(ref _closeOwner, thread, 0);
            if (owner != 0)
            {
                if (waitForRunning && owner != thread)
                {
                    if (!this.HoldsCallerStream()) this.WaitForClose();
                    else using (UninterruptedLock.Enter(_closeGate)) _closeReturnedEarly = true;
                }
                return new List<Exception>();
            }

            this.Disposed = true;
            try
            {
#if DEBUG || TESTING
                CloseBegun?.Invoke();
#endif
                return teardown();
            }
            finally
            {
                using (UninterruptedLock.Enter(_closeGate))
                {
                    _closeFinished = true;
                    Monitor.PulseAll(_closeGate);
                }
            }
        }

        /// <summary>
        /// Delete the teardown's empty WAL by its path, unless a close already returned without waiting:
        /// its caller may have reopened the file and committed into that WAL. Nor when a Shared database's file was
        /// replaced: the WAL at the path may be the new one's. Under the close gate, so a
        /// close that returns early either sees the delete done or prevents it.
        /// </summary>
        internal void DeleteEmptyLog(Action delete)
        {
            using (UninterruptedLock.Enter(_closeGate))
            {
                if (_closeReturnedEarly || _engine?.AdmittedFileReplaced == true) return;
                delete();
            }
        }

        /// <summary>
        /// For a Dispose while another thread's Dispose runs: true in a callback of a caller stream, which must not wait
        /// for the other close (<see cref="RunClose"/>). That close is then told that this one returned.
        /// </summary>
        internal bool LeavesClose()
        {
            if (!this.HoldsCallerStream()) return false;
            using (UninterruptedLock.Enter(_closeGate)) _closeReturnedEarly = true;
            return true;
        }

        /// <summary>This thread runs inside an operation on a caller data or log stream (it holds the stream's lock).</summary>
        private bool HoldsCallerStream() => Holds(_settings?.DataStream) || Holds(_settings?.LogStream);

        private static bool Holds(Stream stream) => stream != null && Monitor.IsEntered(stream);

        private void WaitForClose()
        {
#if DEBUG || TESTING
            if (!Volatile.Read(ref _closeFinished)) WaitingForClose?.Invoke();
#endif
            using (UninterruptedLock.Enter(_closeGate))
                UninterruptedLock.WaitUntil(_closeGate, () => _closeFinished);
        }

        public void Validate()
        {
            this.ThrowIfStopped();
            if (this.Disposed) throw Volatile.Read(ref _exception) ?? LiteException.EngineDisposed();
        }

        /// <summary>
        /// Throw the failure that stopped the engine, if any. Unlike <see cref="Validate"/>, an engine
        /// that is being disposed passes: its close checkpoint still writes (and may promote the format).
        /// </summary>
        internal void ThrowIfStopped()
        {
            var failure = Volatile.Read(ref _exception);
            if (failure != null) throw failure;
        }

        /// <summary>
        /// A failure in one thread closes the engine under the operations of the others. They fail on what is gone then:
        /// throw the failure that stopped the engine instead.
        /// </summary>
        internal void ThrowIfInterrupted(Exception ex)
        {
            if (this.FindInterruption(ex) is Exception failure) throw failure;
        }

        /// <summary>
        /// The same for an exception that is thrown after its catch block, see <see cref="NestingGuard"/>.
        /// </summary>
        internal ExceptionDispatchInfo ReplaceInterrupted(ExceptionDispatchInfo thrown) =>
            this.FindInterruption(thrown.SourceException) is Exception failure ? ExceptionDispatchInfo.Capture(failure) : thrown;

        /// <summary>
        /// What a call that failed with <paramref name="ex"/> reports because another thread closed the engine, by a
        /// Dispose or a failure, or null for <paramref name="ex"/> itself.
        /// </summary>
        internal Exception CutOffError(Exception ex) => this.ClosedUnderCall(ex) ? LiteException.CallCutOff(ex) : this.FindInterruption(ex);

        private Exception FindInterruption(Exception ex)
        {
            var failure = Volatile.Read(ref _exception);

            // The thread that found the failure keeps its own error, and a close for a rebuild says so itself (ClosedUnderCall)
            if (failure == null || _callsRefused || ex == failure || ex == failure.InnerException) return null;

            // The close deletes the file of a sort, and a closed CryptoStream does not support writing
            if (ex is ObjectDisposedException || ex is AggregateException || ex is FileNotFoundException || ex is NotSupportedException ||
                (ex is LiteException lite && (lite.ErrorCode == 0 || lite.ErrorCode == LiteException.ENGINE_DISPOSED ||
                    lite.ErrorCode == LiteException.LOCK_TIMEOUT || lite.ErrorCode == LiteException.INVALID_DATAFILE_STATE ||
                    lite.ErrorCode == LiteException.CHECKSUM_MISMATCH)))
            {
                return failure;
            }

            return null;
        }

        /// <summary>
        /// An operation failed: false when the failure stopped the engine, true when the caller rolls its
        /// transaction back and the engine goes on. An I/O failure or a damaged file stops it for good;
        /// a write or sync failure is recorded first (<see cref="StopAfter"/>). The same error from the
        /// caller's own code or files does not stop it. <paramref name="passesOn"/>: an outer part of the same
        /// operation asks again.
        /// </summary>
        public bool Handle(Exception ex, bool passesOn = false)
        {
            LOG(ex.Message, "ERROR");

            if (passesOn ? this.CallerFailures.Contains(ex) : this.CallerFailures.Take(ex)) return true;

            if (IsFatal(ex))
            {
                this.StopAfter("A write", ex);

                return false;
            }

            return true;
        }

        /// <summary>
        /// An I/O failure or a damaged file
        /// </summary>
        internal static bool IsFatal(Exception ex) => ex is IOException ||
            (ex is LiteException lex && !lex.PreserveStorageOnRefusal &&
                (lex.ErrorCode == LiteException.INVALID_DATAFILE_STATE || lex.ErrorCode == LiteException.CHECKSUM_MISMATCH));

        /// <summary>
        /// Stop the engine after <paramref name="ex"/>. An I/O failure of a write or sync (one that names its
        /// file, <see cref="WriteFailure.FileDataKey"/>) is recorded first as <paramref name="operation"/>.
        /// </summary>
        internal void StopAfter(string operation, Exception ex)
        {
            if (ex is IOException && WriteFailure.NamesFile(ex)) this.Disk?.RecordWriteFailure(operation, ex);
            this.Stop(ex);
        }

#if DEBUG || TESTING
        internal void CrashPoint(string phase)
        {
            Reachability.FaultPoint(phase);
            AtCrashPoint?.Invoke(phase);
            SimulateProcessCrash?.Invoke(phase);
        }
#endif

        internal void Stop(Exception ex)
        {
            this.CompleteStop(ex, this.BeginStop(ex));
        }

        /// <summary>
        /// No write, sync or checkpoint starts while a failure is recorded, also one that passed its
        /// entry check before the failure was recorded: nothing more goes through the handles that
        /// failed (fsyncgate). The refusal carries the original failure as its inner exception.
        /// </summary>
        internal void RequireNoWriteFailure()
        {
            if (this.WriteFailure is WriteFailure failure)
                throw new IOException("Cannot write: an earlier write failed and stopped the engine. " + failure, failure.Cause);
        }

        /// <summary>
        /// Record a write or sync failure before the stop it causes. The first failure wins. An engine
        /// that already stopped without a record stopped for another cause and keeps it.
        /// </summary>
        internal void RecordWriteFailure(WriteFailure failure)
        {
            if (this.Stopped) return;
            Interlocked.CompareExchange(ref _writeFailure, failure, null);
        }

        /// <summary>
        /// Make the engine immediately unusable without running cleanup that can
        /// acquire unrelated locks. The caller later owns <see cref="CompleteStop"/>.
        /// </summary>
        internal bool BeginStop(Exception ex)
        {
            // A completion that failed because the engine was already closed is not a new fatal cause.
            if (this.Disposed) return false;

            // A later completion/cleanup race must not replace the causal failure.
            return Interlocked.CompareExchange(ref _exception, ClosedEngineFailure(ex), null) == null;
        }

        /// <summary>
        /// The engine closed itself for a rebuild and could not open again: every later call throws
        /// <paramref name="failure"/> instead of reporting a Dispose that nobody called.
        /// </summary>
        internal void RefuseCalls(Exception failure)
        {
            if (this.Stopped) return;
            // First: who sees the failure must not take it for the one of a stop.
            _callsRefused = true;
            Interlocked.CompareExchange(ref _exception, failure, null);
        }

        private volatile bool _callsRefused;

        /// <summary>
        /// Finish teardown for the caller that first published a fatal failure.
        /// </summary>
        internal void CompleteStop(Exception ex, bool ownsFailure)
        {
            if (!ownsFailure) return;
            // CompleteStop runs outside disk/index locks. Fence the mapped image
            // before teardown can finish a structural scope or release ownership.
            try { (_settings?.CoordinationSignals as IWriteAdmissionSignals)?.Stopped(_sharedWriterTenure); }
            catch (Exception fenceError) { LOG($"fencing stopped Shared storage failed: {fenceError.Message}", "ERROR"); }
            try { _engine?.Close(ex, this); }
            finally { this.Disposed = true; }
        }

        /// <summary>
        /// What later calls on the closed instance throw: the cause alone reads as if it were still happening.
        /// INVALID_DATAFILE_STATE stays as is, callers match on its error code.
        /// </summary>
        private static Exception ClosedEngineFailure(Exception ex)
        {
            const string RECOVERY = "Dispose and reopen the database before retrying. ";

            if (ex is IOException) return new IOException("Engine closed after an I/O failure. " + RECOVERY + ex.Message, ex);
            if (ex is LiteException lex && (lex.ErrorCode == LiteException.INVALID_DATAFILE_STATE || lex.ErrorCode == LiteException.CHECKSUM_MISMATCH)) return ex;

            return new LiteException(LiteException.ENGINE_DISPOSED, ex, "Engine closed after a transaction completion failure. " + RECOVERY + "{0}", ex.Message);
        }

        internal bool TransformsReads => _settings?.ReadTransform != null;

        public BsonValue ReadTransform(string collection, BsonValue value)
        {
            // A transform set while a query is running applies to later queries of a generated collection.
            if (_settings?.ReadTransform is null || value is MappedRow) return value;

            var result = this.RunReadTransform(collection, value);
            if (value is BsonDocument source && result is BsonDocument target)
                target.IsProjectionValue = source.IsProjectionValue;
            return result;
        }

        // Apart from its caller, which would allocate the closure for every document without a transform.
        private BsonValue RunReadTransform(string collection, BsonValue value) =>
            this.CallerFailures.Run(() => _settings.ReadTransform(collection, value));
    }
}
