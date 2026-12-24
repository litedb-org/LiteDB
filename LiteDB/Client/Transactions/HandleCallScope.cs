using System;
using LiteDB.Engine;

namespace LiteDB
{
    /// <summary>
    /// The wait budget and binding frame of one transaction handle, reused by each of its calls
    /// instead of allocated per call (AS2-PERF-03). A handle's calls never overlap or nest in
    /// themselves (<see cref="LiteTransaction"/> refuses both at entry), so each object is on the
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

        internal static T Invoke<T>(Func<T> action) => action();

        internal static bool Invoke(Action action)
        {
            action();
            return true;
        }
    }
}
