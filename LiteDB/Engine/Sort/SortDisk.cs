using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using LiteDB.Utils;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    /// <summary>
    /// Single instance of TempDisk manage read/write access to temporary disk - used in merge sort
    /// [ThreadSafe]
    /// </summary>
    internal class SortDisk : IDisposable
    {
        private readonly IStreamFactory _factory;
        private readonly StreamPool _pool;
        private readonly Stack<long> _freePositions = new Stack<long>();
        private long _lastContainerPosition = 0;
        private int _rented;
        private readonly int _containerSize;
        private readonly EnginePragmas _pragmas;

        public int ContainerSize => _containerSize;

        // Called for every written container, so that a long sort can show that it goes on.
        internal Action Progress { private get; set; }

        // Containers and their backing file survive query completion until disposal.
        // Asked after a Shared read, so not atomic: that can be slow in a 32-bit process. The position only goes up from
        // -containerSize, and its sign lies in one half of the number, so half of a change gives no wrong answer.
        internal bool HasSpilled => _lastContainerPosition >= 0;

        public SortDisk(IStreamFactory factory, int containerSize, EnginePragmas pragmas)
        {
            ENSURE(containerSize % PAGE_SIZE == 0, "size must be PAGE_SIZE multiple");

            _factory = factory;
            _containerSize = containerSize;
            _pragmas = pragmas;

            _lastContainerPosition = -containerSize;

            _pool = new StreamPool(_factory, false);
        }

        /// <summary>
        /// Get a new reader stream from pool. Must return after use
        /// </summary>
        public Stream GetReader()
        {
            Interlocked.Increment(ref _rented);
            try { return _pool.Rent(); }
            catch
            {
                Interlocked.Decrement(ref _rented);
                throw;
            }
        }

        /// <summary>
        /// Return used open reader stream to be reused in next sort
        /// </summary>
        public void Return(Stream stream)
        {
            try { _pool.Return(stream); }
            finally { Interlocked.Decrement(ref _rented); }
        }

        /// <summary>
        /// Return used disk container position to be reused in next sort
        /// </summary>
        public void Return(long position)
        {
            using (UninterruptedLock.Enter(_freePositions)) _freePositions.Push(position);
        }

        /// <summary>
        /// Get next avaiable disk position - can be a new extend file or reuse container slot
        /// Use thread safe classes to ensure multiple threads access at same time
        /// </summary>
        public long GetContainerPosition()
        {
            using (UninterruptedLock.Enter(_freePositions))
            {
                if (_freePositions.Count != 0) return _freePositions.Pop();
            }

            return Interlocked.Add(ref _lastContainerPosition, _containerSize);
        }

        /// <summary>
        /// Write buffer container data into disk
        /// </summary>
        public void Write(long position, BufferSlice buffer)
        {
#if DEBUG || TESTING
            EngineState.ObserveSortSpill?.Invoke(position);
#endif
            this.Progress?.Invoke();

            var writer = _pool.Writer.Value;

            // there is only a single writer instance, must be lock to ensure only 1 single thread are writing
            lock(writer)
            {
                for (var i = 0; i < _containerSize / PAGE_SIZE; ++i)
                {
                    writer.Position = position + i * PAGE_SIZE;
                    writer.Write(buffer.Array, buffer.Offset + i * PAGE_SIZE, PAGE_SIZE);
                }
            }
        }

        public void Dispose()
        {
            _pool.Dispose();

            try { _factory.Delete(); }
            // Windows keeps a file that an open result still reads. It is temporary: nothing is lost with it.
            catch (IOException) when (Volatile.Read(ref _rented) != 0) { }
        }
    }
}
