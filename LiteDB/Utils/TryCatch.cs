using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;

namespace LiteDB.Utils
{
    internal class TryCatch
    {
        public readonly List<Exception> Exceptions = new List<Exception>();

        public TryCatch()
        {
        }

        public TryCatch(Exception initial)
        {
            this.Exceptions.Add(initial);
        }

        public bool InvalidDatafileState => this.Exceptions.Any(ex => 
            ex is LiteException liteEx && 
            liteEx.ErrorCode == LiteException.INVALID_DATAFILE_STATE);

        [DebuggerHidden]
        public void Catch(Action action)
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                this.Exceptions.Add(ex);
            }
        }

        /// <summary>
        /// Rethrows the failures caught so far: one as itself (original stack
        /// preserved), several wrapped in an AggregateException, none as no-op.
        /// </summary>
        public void RethrowIfAny()
        {
            if (this.Exceptions.Count == 1)
            {
                ExceptionDispatchInfo.Capture(this.Exceptions[0]).Throw();
            }
            if (this.Exceptions.Count > 1)
            {
                throw new AggregateException(this.Exceptions);
            }
        }
    }
}
