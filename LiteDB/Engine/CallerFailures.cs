using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using LiteDB.Utils;

namespace LiteDB.Engine
{
    /// <summary>
    /// Failures of code and files that belong to the caller and run inside an engine operation: a document
    /// source, a read transform, an external $file. They end the operation, but say nothing about the
    /// database, also when they are an I/O or data file error (<see cref="EngineState.Handle"/>).
    /// Recorded by identity, per engine and thread: the same exception can be a storage failure of another
    /// engine, or be thrown in operations of several threads at once.
    /// Filters, not catch blocks, see the errors on their way: a rethrow keeps the stack of the first throw and needs
    /// more on top, which is not there when a deeply nested document has used it up.
    /// </summary>
    internal sealed class CallerFailures
    {
        private readonly EngineState _state;
        private readonly ConditionalWeakTable<Exception, HashSet<int>> _failures = new ConditionalWeakTable<Exception, HashSet<int>>();
        private readonly ConditionalWeakTable<Exception, object> _released = new ConditionalWeakTable<Exception, object>();

        internal CallerFailures(EngineState state) => _state = state;

        internal bool Contains(Exception ex) => this.Find(ex, take: false);

        /// <summary>
        /// Whether the caller failed with this error, ending the record: the operation that asks reports the
        /// error, and when the caller's code throws the same object again, this engine's storage can do so too.
        /// </summary>
        internal bool Take(Exception ex) => this.Find(ex, take: true);

        private bool Find(Exception ex, bool take)
        {
            if (!_failures.TryGetValue(ex, out var threads)) return false;
            var thread = Environment.CurrentManagedThreadId;
            lock (threads) return take ? threads.Remove(thread) : threads.Contains(thread);
        }

        /// <summary>
        /// Record a failure that came out of caller code. Not once the engine stopped: caller code can use this
        /// engine itself, and a storage failure in there has already stopped it.
        /// </summary>
        internal void Record(Exception ex)
        {
            if (_state.Stopped || _released.TryGetValue(ex, out _)) return;
            var threads = _failures.GetValue(ex, _ => new HashSet<int>());
            lock (threads) threads.Add(Environment.CurrentManagedThreadId);
        }

        /// <summary>
        /// The end of a query of this engine failed: a write that reads its documents from that query must not take this
        /// for a failure of the caller, unless it is one.
        /// </summary>
        internal void ReleaseFailed(Exception ex)
        {
            if (!this.Contains(ex)) _released.GetValue(ex, _ => new object());
        }

        /// <summary>
        /// Enumerate a source of the caller, recording what it throws.
        /// </summary>
        internal IEnumerable<T> Track<T>(IEnumerable<T> source)
        {
            var enumerator = this.Run(source.GetEnumerator);
            Exception failure = null;
            try
            {
                while (true)
                {
                    T item;
                    try
                    {
                        if (!enumerator.MoveNext()) yield break;
                        item = enumerator.Current;
                    }
                    catch (Exception ex) when ((failure = ex) == null) { throw; }
                    yield return item;
                }
            }
            finally
            {
                Exception cleanup = null;
                try { enumerator.Dispose(); }
                catch (Exception ex) { cleanup = ex; }
                // Last: an operation of that Dispose can report the same exception object and end its record.
                if (failure != null) this.Record(failure);
                // The same exception object again is no second error: handling it here would end its only record.
                if (cleanup != null && !ReferenceEquals(cleanup, failure))
                {
                    this.Record(cleanup);
                    // Without an error of the source, the consumer gets this one and knows whether an earlier one is reported.
                    if (failure == null) cleanup.Rethrow();
                    // The source's error is reported, and carries this one. Damage stops the engine all the same.
                    failure.Attach(SecondaryFailure.InputRelease, cleanup);
                    _state.Handle(failure, passesOn: true);
                    _state.Handle(cleanup);
                }
            }
        }

        /// <summary>
        /// Run code of the caller, recording what it throws.
        /// </summary>
        internal T Run<T>(Func<T> callback)
        {
            Exception failure = null;
            try { return callback(); }
            catch (Exception ex) when ((failure = ex) == null) { throw; }
            // Last, after what the callback itself runs on the way out.
            finally { if (failure != null) this.Record(failure); }
        }
    }
}
