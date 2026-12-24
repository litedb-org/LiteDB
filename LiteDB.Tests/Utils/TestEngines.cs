using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using LiteDB.Engine;

namespace LiteDB.Tests
{
    /// <summary>
    /// Closes the engines of a test that failed before it did so itself. Otherwise one still holds the
    /// database file when the test deletes it, and on Windows that error can replace the real one. A second
    /// Dispose does nothing, so a file that the engine itself did not release is still noticed.
    /// </summary>
    internal sealed class TestEngines : IDisposable
    {
        private readonly ConcurrentBag<LiteEngine> _engines = new ConcurrentBag<LiteEngine>();

        internal LiteEngine Open(EngineSettings settings)
        {
            var engine = new LiteEngine(settings);
            _engines.Add(engine);
            return engine;
        }

        public void Dispose()
        {
            foreach (var engine in _engines)
            {
                // The failed test can have left a lock behind that a close waits for.
                Task.Factory.StartNew(() => { try { engine.Dispose(); } catch (Exception) { } },
                    CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).Wait(TimeSpan.FromSeconds(30));
            }
        }
    }
}
