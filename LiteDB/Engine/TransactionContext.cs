using System;
using System.Threading;

namespace LiteDB.Engine
{
    // Synchronous binding only. Facade identity is distinct from the host and lease.
    // Ordinary entry points must mask binding for their entire call, including callbacks.
    internal sealed class TransactionContext
    {
        [ThreadStatic] private static TransactionContext _current;
        [ThreadStatic] private static Ticket _ticket;
        [ThreadStatic] private static Binding _frames;
        private int _executing;
        internal readonly LiteEngine Engine;
        internal readonly object Host;
        internal readonly object Facade;
        internal readonly TransactionLease Lease;
        internal TransactionService Transaction;
        internal bool Aborted;
        internal volatile LiteTransactionState Outcome = LiteTransactionState.Active;

        internal TransactionContext(LiteEngine engine, object host, object facade)
        {
            Engine = engine;
            Host = host;
            Facade = facade;
            Lease = TransactionLease.Handle(facade);
        }

        internal static TransactionContext For(LiteEngine engine) =>
            ReferenceEquals(_current?.Engine, engine) ? _current : null;

        internal static TransactionContext For(TransactionMonitor monitor) =>
            ReferenceEquals(_current?.Facade, monitor.Owner) ? _current : null;

        internal static bool IsExecutingOwner(object owner)
        {
            for (var frame = _frames; frame != null; frame = frame.PreviousFrame)
                if (ReferenceEquals(frame.Context.Lease.LockOwner, owner)) return true;
            return false;
        }

        // Also sees a frame whose binding an ordinary nested call has masked.
        internal static bool IsExecutingFacade(object facade)
        {
            for (var frame = _frames; frame != null; frame = frame.PreviousFrame)
                if (ReferenceEquals(frame.Context.Facade, facade)) return true;
            return false;
        }

        internal static bool IsThreadClear => _current == null && _ticket == null && _frames == null;

        internal T Execute<T>(Func<T> action)
        {
            using var budget = new TransactionWaitBudget(Engine.HandleTimeout, Engine.WaitBudgetKey);
            if (Interlocked.CompareExchange(ref _executing, 1, 0) != 0)
                throw new InvalidOperationException("A handle already has an executing operation.");
            using var frame = Enter(this);
            var previous = _current;
            var previousTicket = _ticket;
            try
            {
                Engine.ValidateHandleContext(this);
                if (Transaction == null || Transaction.State != TransactionState.Active)
                    throw new InvalidOperationException("The handle transaction is no longer active.");
                _current = this;
                _ticket = null;
                return action();
            }
            finally
            {
                _current = previous;
                _ticket = previousTicket;
                Volatile.Write(ref _executing, 0);
            }
        }

        internal T Invoke<T>(Func<LiteEngine, T> action) => Execute(() =>
        {
            using (Dispatch(Engine)) return action(Engine);
        });

        internal static T Unbound<T>(Func<T> action)
        {
            using (MaskBinding()) return action();
        }

        internal static BindingMask MaskBinding() => new BindingMask(true);

        internal readonly struct BindingMask : IDisposable
        {
            private readonly TransactionContext _previous;
            private readonly Ticket _previousTicket;
            internal BindingMask(bool mask)
            {
                _previous = _current;
                _previousTicket = _ticket;
                if (_previous != null) _current = null;
                if (_previousTicket != null) _ticket = null;
                // Keep execution frames: callbacks must still refuse self-waits.
            }
            public void Dispose()
            {
                // Ordinary reads normally enter and leave with both fields clear. Avoid
                // redundant root writes, but still restore state changed by a callback.
                if (!ReferenceEquals(_current, _previous)) _current = _previous;
                if (!ReferenceEquals(_ticket, _previousTicket)) _ticket = _previousTicket;
            }
        }

        internal static IDisposable Enter(TransactionContext context) => new Binding(context).Push();

        /// <summary>
        /// A binding frame allocated once and pushed by <see cref="Enter(IDisposable)"/> per call.
        /// Only for an owner whose calls never nest in themselves (one transaction handle's calls,
        /// which refuse overlap and reentry), so the frame is on the thread's chain at most once.
        /// </summary>
        internal static IDisposable CreateFrame(TransactionContext context) => new Binding(context);

        internal static IDisposable Enter(IDisposable frame) => ((Binding)frame).Push();

        /// <summary>
        /// The calling thread is bound to <paramref name="context"/> with no dispatch ticket: a nested
        /// binding of the same context would push a redundant frame and restore the same state.
        /// </summary>
        internal static bool IsBound(TransactionContext context) =>
            ReferenceEquals(_current, context) && _ticket == null && ReferenceEquals(_frames?.Context, context);

        private sealed class Binding : IDisposable
        {
            internal Binding PreviousFrame;
            internal readonly TransactionContext Context;
            private TransactionContext _previous;
            private Ticket _previousTicket;
            internal Binding(TransactionContext context) => Context = context;
            internal Binding Push()
            {
                PreviousFrame = _frames;
                _previous = _current;
                _previousTicket = _ticket;
                _frames = this;
                _current = Context;
                _ticket = null;
                return this;
            }
            public void Dispose()
            {
                _frames = PreviousFrame;
                _current = _previous;
                _ticket = _previousTicket;
                PreviousFrame = null;
                _previous = null;
                _previousTicket = null;
            }
        }

        internal static DispatchScope Dispatch(LiteEngine engine) => new DispatchScope(engine);

        internal static bool ConsumeDispatch(LiteEngine engine)
        {
            var ticket = _ticket;
            if (ticket == null || !ReferenceEquals(ticket.Engine, engine) ||
                !ReferenceEquals(ticket.Context, For(engine))) return false;
            engine.ValidateHandleContext(ticket.Context);
            _ticket = null;
            return true;
        }

        private sealed class Ticket
        {
            internal readonly LiteEngine Engine;
            internal readonly TransactionContext Context;
            internal Ticket(LiteEngine engine, TransactionContext context) { Engine = engine; Context = context; }
        }

        internal readonly struct DispatchScope : IDisposable
        {
            private readonly Ticket _previous;
            internal DispatchScope(LiteEngine engine)
            {
                _previous = _ticket;
                var context = For(engine);
                _ticket = context == null ? null : new Ticket(engine, context);
            }
            public void Dispose() => _ticket = _previous;
        }
    }
}
