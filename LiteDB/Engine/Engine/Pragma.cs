using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    public partial class LiteEngine
    {
        /// <summary>
        /// Get engine internal pragma value
        /// </summary>
        public BsonValue Pragma(string name)
        {
            this.ValidatePublicDispatch();
            _state.Validate();
            return _header.Pragmas.Get(name);
        }

        /// <summary>
        /// Take over the size limit of a rebuilt database. Its file can be larger than the limit: by one page when
        /// it was full, or by more when the limit was stored by an earlier version.
        /// </summary>
        internal void RestoreLimitSize(long limit) =>
            this.Pragma(Pragmas.LIMIT_SIZE, Math.Max(limit, (_header.LastPageID + 1L) * PAGE_SIZE));

        /// <summary>
        /// Set engine pragma new value (some pragmas will be affected only after realod)
        /// </summary>
        public bool Pragma(string name, BsonValue value)
        {
            if (value == null) throw new ArgumentNullException(nameof(value));

            this.ValidatePublicDispatch();
            this.RefuseHandleMaintenance();
            this.EnsureWriteAllowed();
            using (TransactionContext.Dispatch(this))
                if (this.Pragma(name) == value) return false;

            if (_locker.IsInTransaction) throw LiteException.AlreadyExistsTransaction();

            // User input errors must be raised before transaction completion.
            // Throwing from the commit callback is treated as a potentially partial
            // persistence failure and intentionally closes the engine.
            _header.Pragmas.Validate(name, value);

            // do a inside transaction to edit pragma on commit event	
            return this.AutoTransaction(transaction =>
            {
                transaction.Pages.Commit += (h) =>
                {
                    h.Pragmas.Set(name, value, false);
                };

                return true;
            });
        }
    }
}
