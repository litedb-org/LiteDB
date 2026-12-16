#if NET8_0_OR_GREATER
using System;
using System.IO;
using System.Threading;
using LiteDB.Utils;
using Microsoft.Win32.SafeHandles;

namespace LiteDB.Engine
{
    /// <summary>
    /// Optional early device flush of a cache-only (DurableCommits=false) plain file WAL on an
    /// overlapped Windows handle, after a WAL batch of at least <see cref="Interval"/> bytes of frames. It runs on
    /// a pool thread while the writer keeps preparing pages, so the checkpoint's WAL barrier finds
    /// less to write. Like the Linux writeback start it is a hint: it claims no durability, removes
    /// no barrier and changes no write order or byte; it only makes bytes already written durable
    /// earlier, which the OS lazy writer may do at any time.
    ///
    /// A failed flush may have consumed the error a later barrier needs (the dirty pages can be
    /// dropped). The failure is therefore sticky: <see cref="Drain"/>, which every device barrier
    /// of this WAL calls first, rethrows it for the rest of the stream's life. Storage that cannot
    /// sync at all only turns the hint off; the barrier keeps its own degrade path (#2242).
    /// </summary>
    internal sealed class WalEarlyFlush
    {
        internal const long Interval = 4 * 1024 * 1024;
        private const int Idle = 0, Queued = 1, Running = 2;

        private readonly SafeFileHandle _handle;
        private readonly string _path;
        private readonly Func<Exception> _fault;
        private readonly ManualResetEventSlim _idle = new ManualResetEventSlim(true);
        private long _pending;
        private int _state;
        private volatile bool _disabled;
        private volatile Exception _failure;

        /// <summary>Caller holds the WAL writer monitor: exposing the handle flushes FileStream buffers.</summary>
        internal WalEarlyFlush(FileStream file, Func<Exception> fault = null)
        {
            _handle = file.SafeFileHandle;
            _path = file.Name;
            _fault = fault;
        }

        internal bool Disabled => _disabled;
        internal int Started;

        /// <summary>Count frame bytes the writer just wrote. Caller holds the WAL writer monitor.</summary>
        internal void Written(long bytes) => _pending += bytes;

        /// <summary>
        /// At the end of a WAL batch, queue a flush when this batch wrote enough bytes and none is
        /// pending. Caller holds the WAL writer monitor.
        /// </summary>
        internal void Start()
        {
            // Only a batch that itself brought an interval of frames (a safepoint or a large
            // commit) starts a flush: a stream of small commits never writes beside a flush.
            var batch = _pending;
            _pending = 0;
            if (_disabled || _failure != null || batch < Interval) return;
            if (Volatile.Read(ref _state) != Idle) return;
            _idle.Reset();
            Volatile.Write(ref _state, Queued);
            Started++;
            ThreadPool.UnsafeQueueUserWorkItem(state => ((WalEarlyFlush)state).Run(), this);
        }

        private void Run()
        {
            if (Interlocked.CompareExchange(ref _state, Running, Queued) != Queued) return;
            var added = false;
            try
            {
                _handle.DangerousAddRef(ref added);
#if DEBUG || TESTING
                Reachability.FaultPoint("EarlyLogFlushFault");
                var fault = _fault?.Invoke();
                if (fault != null) throw fault;
#endif
                RandomAccess.FlushToDisk(_handle);
            }
            catch (ObjectDisposedException) when (!added)
            {
                // The WAL closed before the flush started: nothing to report.
            }
            catch (Exception error)
            {
                if (DiskService.IsDurableFlushUnsupported(error)) _disabled = true;
                else _failure = error;
            }
            finally
            {
                if (added) _handle.DangerousRelease();
                // Signal before going idle: a later Start resets the event only after this.
                _idle.Set();
                Volatile.Write(ref _state, Idle);
            }
        }

        /// <summary>
        /// Before a device barrier of this WAL, and on close: wait for a running flush (a queued
        /// one is withdrawn; the barrier's own sync covers its bytes), then report a recorded
        /// failure. Every later call reports it again.
        /// </summary>
        internal void Drain()
        {
            _pending = 0;
            if (Interlocked.CompareExchange(ref _state, Idle, Queued) == Queued) _idle.Set();
            else _idle.Wait();
            var failure = _failure;
            if (failure != null)
                throw new IOException($"An early flush of WAL '{_path}' failed; its frames may not be durable.", failure);
        }

        /// <summary>Wait for a running flush without reporting its result.</summary>
        internal void Close()
        {
            if (Interlocked.CompareExchange(ref _state, Idle, Queued) == Queued) _idle.Set();
            else _idle.Wait();
        }
    }
}
#endif
