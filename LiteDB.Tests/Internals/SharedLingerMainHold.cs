#if NET8_0_OR_GREATER
using System;
using System.Threading;
using LiteDB.Client.Shared;
using LiteDB.Engine;

namespace LiteDB.Internals
{
    /// <summary>
    /// Holds a database's main mutex (with its &lt;db&gt;-lock, as every writer takes it) on a thread of
    /// its own, from construction until <see cref="Release"/>. Tests use it to make the idle step's one
    /// tenure reacquisition time out for real (fix round of review r-linger-onp5), so that the close
    /// after it runs as it does when a writable peer takes main first.
    /// </summary>
    internal sealed class SharedLingerMainHold : IDisposable
    {
        private readonly ManualResetEventSlim _held = new ManualResetEventSlim();
        private readonly ManualResetEventSlim _release = new ManualResetEventSlim();
        private readonly ManualResetEventSlim _released = new ManualResetEventSlim();
        private readonly Thread _thread;
        private Exception _error;

        internal SharedLingerMainHold(string filename)
        {
            _thread = new Thread(() =>
            {
                try
                {
                    using var main = new SharedMainMutex(new EngineSettings { Filename = filename, SharedOneFile = true });
                    if (!main.TryEnter(TimeSpan.FromSeconds(20), out _)) throw new TimeoutException("The main mutex was not available to hold.");
                    _held.Set();
                    _release.Wait(TimeSpan.FromSeconds(60));
                    main.Exit();
                }
                catch (Exception error) { _error = error; }
                finally
                {
                    _held.Set();
                    _released.Set();
                }
            }) { IsBackground = true, Name = "linger test main holder" };
            _thread.Start();
            if (!_held.Wait(TimeSpan.FromSeconds(30))) throw new TimeoutException("The main holder did not start.");
            if (_error != null) throw new InvalidOperationException("The main holder failed.", _error);
        }

        /// <summary>Release main and wait until it is released. Idempotent; callable from any thread.</summary>
        internal void Release()
        {
            _release.Set();
            if (!_released.Wait(TimeSpan.FromSeconds(30))) throw new TimeoutException("The main holder did not release.");
        }

        public void Dispose()
        {
            Release();
            _thread.Join(TimeSpan.FromSeconds(30));
            _held.Dispose();
            _release.Dispose();
            _released.Dispose();
        }
    }
}
#endif
