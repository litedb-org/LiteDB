using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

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
            if (_state.Stopped) return;
            var threads = _failures.GetValue(ex, _ => new HashSet<int>());
            lock (threads) threads.Add(Environment.CurrentManagedThreadId);
        }

        /// <summary>
        /// Enumerate a source of the caller, recording what it throws.
        /// </summary>
        internal IEnumerable<T> Track<T>(IEnumerable<T> source)
        {
            var enumerator = this.Run(source.GetEnumerator);
            var completed = false;
            Exception failure = null;
            try
            {
                while (true)
                {
                    T item;
                    try
                    {
                        if (!enumerator.MoveNext())
                        {
                            completed = true;
                            yield break;
                        }
                        item = enumerator.Current;
                    }
                    catch (Exception ex) when ((failure = ex) == null) { throw; }
                    yield return item;
                }
            }
            finally
            {
                if (completed) this.Run(() => { enumerator.Dispose(); return true; });
                else
                {
                    // The source failed, or the operation did and ends the source early. That error is reported and
                    // decides what happens to the engine: one of this Dispose must not replace it.
                    try { enumerator.Dispose(); }
                    catch (Exception) { }
                    // Last: an operation of that Dispose can report the same exception object and end its record.
                    if (failure != null) this.Record(failure);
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
