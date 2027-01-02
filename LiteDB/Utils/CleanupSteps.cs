using System;

namespace LiteDB.Utils
{
    /// <summary>
    /// Steps of a cleanup that all run. The first error is thrown at the end, and carries the next one (#2803).
    /// </summary>
    internal sealed class CleanupSteps
    {
        private Exception _first;

        internal void Run(Action step)
        {
            try { step(); }
            catch (Exception error) { _first = _first.Then(SecondaryFailure.SharedRelease, error); }
        }

        internal void ThrowFirst() => _first.Rethrow();
    }
}
