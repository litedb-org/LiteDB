using System;
using System.Collections.Generic;
using LiteDB.Engine;

namespace LiteDB
{
    /// <summary>
    /// The wait budget and binding frame of one transaction handle, reused by each of its calls
    /// instead of allocated per call (AS2-PERF-03), and whether the call is in client code now.
    /// A handle's calls never overlap, and a step of its own query inside one of them runs in that call's
    /// scope (<see cref="LiteTransaction"/> sees to both at entry), so each object is on the
    /// thread's budget and frame chains at most once. Bound enumerators and readers pass state to
    /// cached delegates (the Run and Dispatch overloads with state), so a streamed row allocates no
    /// closure either.
    /// </summary>
    internal sealed class HandleCallScope
    {
        private readonly TransactionWaitBudget _budget = TransactionWaitBudget.Reusable();
        private IDisposable _frame;

        internal IDisposable Budget(LiteEngine engine) => _budget.Begin(engine.HandleTimeout, engine.WaitBudgetKey);

        internal IDisposable Bind(TransactionContext context) =>
            TransactionContext.Enter(_frame ?? (_frame = TransactionContext.CreateFrame(context)));

        /// <summary>Completion: the frame names the context, which roots the engine and facade graph.</summary>
        internal void Release() => _frame = null;

        // The members below belong to the thread that executes the call.
        private bool _nested;

        /// <summary>
        /// The call runs client or user code, with the engine idle or between two input documents of a
        /// statement. Only then may a query of the handle be read on inside the call: every document and
        /// index entry is complete. False inside an engine operation, whose callbacks (a caller's stream, a
        /// ReadTransform) can run while a page is half written.
        /// </summary>
        internal bool InClientCode { get; set; }

        /// <summary>
        /// A nested read failed: the statement around it may be half done, so its refusal is not one
        /// "before mutation" for this call.
        /// </summary>
        internal bool NestedFailed { get; private set; }

        /// <summary>The caller's code swallowed the failure of a nested read. It ends the handle like any other.</summary>
        internal void ThrowIfNestedFailed()
        {
            if (NestedFailed) throw new InvalidOperationException("A query of the transaction handle failed inside this call.");
        }

        internal void Begin()
        {
            InClientCode = true;
            NestedFailed = false;
        }

        /// <summary>Read on in a query of the handle inside its executing call.</summary>
        internal T Nested<TState, T>(TState state, Func<TState, T> action)
        {
            var outer = _nested;
            var failed = _nested = true;
            try
            {
                var result = action(state);
                failed = false;
                return result;
            }
            finally
            {
                _nested = outer;
                if (failed) NestedFailed = true;
            }
        }

        /// <summary>
        /// A nested query only reads. One that writes would be a statement inside another, and one that
        /// waits for a collection lock can be refused, which counts as "nothing changed yet".
        /// </summary>
        internal void BeforeQuery(Query query)
        {
            if (_nested && (query.Into != null || query.ForUpdate))
                throw new InvalidOperationException("A query with INTO or FOR UPDATE cannot run inside another call of " +
                    "its transaction handle. Run it first, and use ToList() to keep its result.");
        }

        /// <summary>
        /// The input of a statement. The engine asks for the next document only when it is done with the
        /// one before, so the caller's sequence runs as client code.
        /// </summary>
        internal IEnumerable<T> Input<T>(IEnumerable<T> source) =>
            source == null || source is T[] ? source : this.ClientInput(source);

        private IEnumerable<T> ClientInput<T>(IEnumerable<T> source)
        {
            IEnumerator<T> enumerator;
            InClientCode = true;
            try { enumerator = source.GetEnumerator(); }
            finally { InClientCode = false; }
            try
            {
                while (this.Next(enumerator, out var item)) yield return item;
            }
            finally
            {
                InClientCode = true;
                try { enumerator.Dispose(); }
                finally { InClientCode = false; }
            }
        }

        private bool Next<T>(IEnumerator<T> enumerator, out T item)
        {
            InClientCode = true;
            try
            {
                var next = enumerator.MoveNext();
                this.ThrowIfNestedFailed();
                item = next ? enumerator.Current : default;
                return next;
            }
            finally { InClientCode = false; }
        }

        internal static T Invoke<T>(Func<T> action) => action();

        internal static bool Invoke(Action action)
        {
            action();
            return true;
        }
    }
}
