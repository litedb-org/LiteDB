using System;
using System.Collections.Generic;
using System.Threading;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    /// <summary>
    /// Bounded transaction registration without a monitor lock. Each slot owns
    /// one transaction reference; readers copy references with acquire semantics
    /// and never enumerate a collection that another thread can resize.
    /// A slot only publishes the reference. Who removed a transaction, and so gives back
    /// its capacity, is decided by <see cref="TransactionService.ClaimRegistration"/>.
    /// </summary>
    internal sealed class TransactionRegistry
    {
        private readonly TransactionService[] _slots = new TransactionService[MAX_OPEN_TRANSACTIONS];
        private int _count;
        private int _closed;

#if DEBUG || TESTING
        /// <summary>
        /// Test hook between the steps of an operation: "publishing" (registered, not in a slot yet),
        /// "published" (in a slot, not returned to its creator yet),
        /// "drained" (closing emptied a slot, not claimed yet), "claimed" (removal won, slot not empty yet).
        /// </summary>
        internal Action<string> RegistrationStage;
#endif

        public void Add(TransactionService transaction)
        {
            // Reserve capacity before publishing. A moving vacancy must not
            // cause a spurious "full" result during a single slot scan.
            while (true)
            {
                this.ThrowIfClosed();
                var count = Volatile.Read(ref _count);
                if (count == _slots.Length) throw new LiteException(0, "Maximum number of transactions reached");
                if (Interlocked.CompareExchange(ref _count, count + 1, count) == count) break;
            }

            // Before publication: closing can take the transaction as soon as a slot holds it.
            transaction.MarkRegistered();
#if DEBUG || TESTING
            RegistrationStage?.Invoke("publishing");
#endif

            while (true)
            {
                for (var i = 0; i < _slots.Length; i++)
                {
                    if (Volatile.Read(ref _slots[i]) == null &&
                        Interlocked.CompareExchange(ref _slots[i], transaction, null) == null)
                    {
                        // Shutdown may have drained this slot before publication.
                        // A late publisher must reclaim its own registration.
                        if (Volatile.Read(ref _closed) != 0)
                        {
                            this.Remove(transaction);
                            throw new ObjectDisposedException(nameof(TransactionRegistry));
                        }
#if DEBUG || TESTING
                        RegistrationStage?.Invoke("published");
#endif
                        return;
                    }
                }
            }
        }

        public ICollection<TransactionService> Close()
        {
            Interlocked.Exchange(ref _closed, 1);
            var transactions = new List<TransactionService>();
            for (var i = 0; i < _slots.Length; i++)
            {
                var transaction = Interlocked.Exchange(ref _slots[i], null);
                if (transaction == null) continue;
#if DEBUG || TESTING
                RegistrationStage?.Invoke("drained");
#endif
                // A removal that claimed it first gives back the capacity.
                if (!transaction.ClaimRegistration()) continue;
                Interlocked.Decrement(ref _count);
                transactions.Add(transaction);
            }
            return transactions;
        }

        internal bool Closed => Volatile.Read(ref _closed) != 0;

        private void ThrowIfClosed()
        {
            if (Volatile.Read(ref _closed) != 0) throw new ObjectDisposedException(nameof(TransactionRegistry));
        }

        /// <summary>
        /// Remove a transaction. At most one caller gets true, and nobody does once <see cref="Close"/> took it.
        /// The answer does not decide who returns the lease: <see cref="TransactionLease.TryReturn"/> does.
        /// </summary>
        public bool Remove(TransactionService transaction)
        {
            // The reference returned by a CompareExchange that stores null must not decide this:
            // on ARM64 without LSE atomics (every Native AOT build for Linux and Windows) a
            // collection can move the object before the comparison, so a successful swap looks
            // failed and the capacity is never given back (#3206, dotnet/runtime#139805).
            if (!transaction.ClaimRegistration()) return false;
#if DEBUG || TESTING
            RegistrationStage?.Invoke("claimed");
#endif
            for (var i = 0; i < _slots.Length; i++)
            {
                if (!ReferenceEquals(Volatile.Read(ref _slots[i]), transaction)) continue;
                // Only the claim's owner and closing empty an occupied slot. A slot that
                // closing emptied can be reused only by an Add that will refuse and
                // remove itself, so this write never hides a live transaction.
                Volatile.Write(ref _slots[i], null);
                break;
            }
            // After the slot is empty, so reserved capacity always finds a vacancy.
            Interlocked.Decrement(ref _count);
            return true;
        }

        public TransactionService FindForThread(Thread thread)
        {
            for (var i = 0; i < _slots.Length; i++)
            {
                var transaction = Volatile.Read(ref _slots[i]);
                if (transaction != null && transaction.Lease.Kind == TransactionOwnerKind.Legacy &&
                    ReferenceEquals(transaction.OwnerThread, thread)) return transaction;
            }

            return null;
        }

        public ICollection<TransactionService> Snapshot()
        {
            var transactions = new List<TransactionService>();
            for (var i = 0; i < _slots.Length; i++)
            {
                var transaction = Volatile.Read(ref _slots[i]);
                if (transaction != null) transactions.Add(transaction);
            }

            return transactions;
        }
    }
}
