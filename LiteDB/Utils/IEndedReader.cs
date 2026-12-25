using System;

namespace LiteDB.Utils
{
    /// <summary>A reader whose failed end can be attached to an error that the reader does not know of (#2803).</summary>
    internal interface IEndedReader
    {
        /// <summary>The caller gets another error than <paramref name="cleanup"/>: a damaged file stops the engine all the same.</summary>
        void StopOnDamage(Exception cleanup);
    }
}
