using System;
using LiteDB.Client.Shared;
using LiteDB.Utils;

namespace LiteDB.Engine
{
    public partial class LiteEngine : ICallReports
    {
        /// <summary>The last failed call of each thread: of a database on this engine, or of a transaction handle.</summary>
        internal SharedCallFailure CallFailure { get; } = new SharedCallFailure();

        void ICallReports.Failed(Exception error) => this.CallFailure.Failed(error);
    }
}
