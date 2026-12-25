using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace LiteDB.Engine
{
    /// <summary>
    /// Failures of code and files that belong to the caller and run inside an engine operation: a document
    /// source, a read transform, an external $file. They end the operation, but say nothing about the
    /// database, also when they are an I/O or data file error (<see cref="EngineState.Handle"/>).
    /// Recorded by identity and per engine: the same exception can be a storage failure of another engine.
    /// </summary>
    internal sealed class CallerFailures
    {
        private readonly EngineState _state;
        private readonly ConditionalWeakTable<Exception, object> _failures = new ConditionalWeakTable<Exception, object>();

        internal CallerFailures(EngineState state) => _state = state;

        internal bool Contains(Exception ex) => _failures.TryGetValue(ex, out _);

        /// <summary>
        /// Whether the caller failed with this error, ending the record: the operation that asks reports the
        /// error, and when the caller's code throws the same object again, this engine's storage can do so too.
        /// </summary>
        internal bool Take(Exception ex) => _failures.Remove(ex);

        /// <summary>
        /// Record a failure that came out of caller code. Not once the engine stopped: caller code can use this
        /// engine itself, and a storage failure in there has already stopped it.
        /// </summary>
        internal void Record(Exception ex)
        {
            if (!_state.Stopped) _failures.GetValue(ex, _ => this);
        }

        /// <summary>
        /// Enumerate a source of the caller, recording what it throws.
        /// </summary>
        internal IEnumerable<T> Track<T>(IEnumerable<T> source)
        {
            var enumerator = this.Run(source.GetEnumerator);
            var completed = false;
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
                    catch (Exception ex)
                    {
                        completed = true;
                        this.Record(ex);
                        throw;
                    }
                    yield return item;
                }
            }
            finally
            {
                // An operation that failed by itself ends the source early. Its own error decides what happens
                // to the engine, so an error of that Dispose must not replace it.
                try { this.Run(() => { enumerator.Dispose(); return true; }); }
                catch (Exception) when (!completed) { }
            }
        }

        /// <summary>
        /// Run code of the caller, recording what it throws.
        /// </summary>
        internal T Run<T>(Func<T> callback)
        {
            try
            {
                return callback();
            }
            catch (Exception ex)
            {
                this.Record(ex);
                throw;
            }
        }
    }
}
