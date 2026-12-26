using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;

namespace LiteDB
{
    /// <summary>
    /// Ends recursion over nested documents and arrays with a <see cref="LiteException"/> before the thread's
    /// stack overflows, which would end the process. Released versions stored documents of any depth, and those
    /// are still read. Enter each container, and call <see cref="Exit"/> when <see cref="Enter"/> returned true.
    /// Code that can continue without recursion asks <see cref="HasStack"/> instead.
    /// A throw in a catch block, also a plain rethrow, starts on top of the stack that the caught exception still uses,
    /// and a refusal leaves room for one. So code on the way out of a recursion throws after its catch blocks. It still
    /// cleans up inside them: an aborted thread does not run what follows a catch block.
    /// </summary>
    internal static class NestingGuard
    {
        /// <summary>
        /// Stack still used once the runtime reports a low stack (128 KB left, 64 KB on 32-bit). A thread that starts
        /// with less than that must still handle ordinary documents, so the report alone is no reason to refuse.
        /// The rest is for the innermost call, for throwing, and for the exception filters of the mapper. On 64-bit
        /// Windows a throw alone took up to 48 KB, and the last 20 KB of a stack cannot be used. The runtime does
        /// not tell how much is left, so recursion that begins with less than about 100 KB is not protected.
        /// </summary>
        private static readonly long LowStackBytes = IntPtr.Size == 8 ? 32 * 1024 : 16 * 1024;

        /// <summary>Where the stack was when it was first reported low, 0 while it is not.</summary>
        [ThreadStatic]
        private static long _lowStackStart;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool Enter() => !HasStack() && EnterLowStack();

        private static unsafe bool EnterLowStack()
        {
            byte here;
            var position = (long)&here;

            if (_lowStackStart == 0)
            {
                _lowStackStart = position;
                return true;
            }

            if (_lowStackStart - position > LowStackBytes) throw LiteException.DocumentNestingStack();

            return false;
        }

        internal static void Exit() => _lowStackStart = 0;

        /// <summary>
        /// Keep an exception to throw it after the catch block. A sort of the runtime wraps what its comparer throws in an
        /// InvalidOperationException: a refusal comes out of it with its own error code.
        /// Types derived from it are errors of the caller, and stay.
        /// </summary>
        internal static ExceptionDispatchInfo Capture(Exception error) =>
            ExceptionDispatchInfo.Capture(error.GetType() == typeof(InvalidOperationException) && error.InnerException is LiteException { StackExhausted: true } ? error.InnerException : error);

#if NETSTANDARD2_0
        // Missing from the netstandard2.0 contract and from .NET Framework, present in every .NET Core runtime.
        private static readonly Func<bool> _tryEnsureStack = (Func<bool>)typeof(RuntimeHelpers)
            .GetMethod("TryEnsureSufficientExecutionStack", BindingFlags.Public | BindingFlags.Static, null, Type.EmptyTypes, null)
            ?.CreateDelegate(typeof(Func<bool>));

        internal static bool HasStack()
        {
            if (_tryEnsureStack != null) return _tryEnsureStack();

            try
            {
                RuntimeHelpers.EnsureSufficientExecutionStack();
                return true;
            }
            catch (InsufficientExecutionStackException)
            {
                return false;
            }
        }
#else
        internal static bool HasStack() => RuntimeHelpers.TryEnsureSufficientExecutionStack();
#endif
    }
}
