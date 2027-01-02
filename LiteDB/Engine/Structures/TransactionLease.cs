using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;

namespace LiteDB.Engine
{
    internal enum TransactionOwnerKind { Legacy, Handle }

    // Facade identity and transaction identity are orthogonal. A lease is never
    // reused: delayed cleanup retains this exact lease reference, which is its identity.
    internal sealed class TransactionLease
    {
        private const int FRESH = 0, CLAIMED = 1, TAKEN = 2, RETURNED = 3;

        // One int, so that the lease costs a query no memory beyond its own object.
        private int _state;
        internal object Facade { get; }
        internal TransactionOwnerKind Kind { get; }
        internal Thread Thread { get; }
        internal HandleCallLifetime Calls { get; }
        internal object Admission => Kind == TransactionOwnerKind.Legacy ? (object)Thread : this;
        internal object LockOwner => Admission;

        private TransactionLease(object facade, TransactionOwnerKind kind)
        {
            Facade = facade ?? throw new ArgumentNullException(nameof(facade));
            Kind = kind;
            Calls = kind == TransactionOwnerKind.Handle ? new HandleCallLifetime() : null;
            Thread = kind == TransactionOwnerKind.Legacy ? System.Threading.Thread.CurrentThread : null;
        }

        internal void Claim()
        {
            if (Interlocked.CompareExchange(ref _state, CLAIMED, FRESH) != FRESH)
                throw new InvalidOperationException("A transaction lease cannot be reused.");
        }

        /// <summary>
        /// The gate has admitted this lease. Not called for a transaction inside an exclusive
        /// operation of its own thread, which is admitted without one.
        /// </summary>
        internal void Take() => Volatile.Write(ref _state, TAKEN);

        /// <summary>
        /// Whether the caller has to give the admission back to the gate: true once for a lease that
        /// was taken, whoever asks. The gate counts ordinary leases per thread, across the facades
        /// of a host, so a second return would take the lease of another reader of that thread.
        /// </summary>
        internal bool TryReturn() => Interlocked.CompareExchange(ref _state, RETURNED, TAKEN) == TAKEN;

        internal static TransactionLease Legacy(object facade) => new TransactionLease(facade, TransactionOwnerKind.Legacy);
        internal static TransactionLease Handle(object facade) => new TransactionLease(facade, TransactionOwnerKind.Handle);
    }

    internal sealed class ReferenceOwnerComparer : IEqualityComparer<object>
    {
        internal static readonly ReferenceOwnerComparer Instance = new ReferenceOwnerComparer();
        public new bool Equals(object x, object y) => ReferenceEquals(x, y);
        public int GetHashCode(object obj) => RuntimeHelpers.GetHashCode(obj);
    }
}
