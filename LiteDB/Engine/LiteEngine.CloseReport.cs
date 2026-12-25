using System;
using System.Collections.Generic;
using LiteDB.Client.Shared;

namespace LiteDB.Engine
{
    public partial class LiteEngine
    {
        // What ended this engine's close checkpoint, if anything did.
        private Exception _closeCheckpointFailure;

        /// <summary>
        /// Report what an ordinary close of this engine returned: nobody gets it as an exception (#3047). An engine
        /// of one Shared call (not <paramref name="final"/>) that only failed its checkpoint did an automatic one.
        /// </summary>
        internal void ReportClose(List<Exception> errors, bool final = true)
        {
            if (errors.Count == 0) return;
            var checkpoint = _closeCheckpointFailure;
            CloseReports.Add(_settings, errors, checkpoint,
                automatic: !final && checkpoint != null && errors.Count == 1);
        }
    }
}
