using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading;

namespace LiteDB.Tests
{
    /// <summary>Documents of an exact nesting depth, and a walk over them that does not recurse.</summary>
    internal static class NestedDocuments
    {
        /// <summary>{_id, Value} holding <paramref name="containers"/> documents and arrays, itself included.</summary>
        public static BsonDocument Create(BsonValue id, int containers, Func<int, bool> isArray = null)
        {
            BsonValue value = new BsonDocument { ["leaf"] = true };

            for (var level = 0; level < containers - 2; level++)
            {
                value = isArray?.Invoke(level) == true
                    ? (BsonValue)new BsonArray { value }
                    : new BsonDocument { ["next"] = value };
            }

            return new BsonDocument { ["_id"] = id, ["Value"] = value };
        }

        /// <summary>Containers from the document down to its leaf; throws unless every level is intact.</summary>
        public static int Depth(BsonDocument document)
        {
            var depth = 1;

            for (var value = document["Value"]; ; depth++)
            {
                if (value.IsArray)
                {
                    if (value.AsArray.Count != 1) throw new InvalidOperationException("array changed at " + depth);
                    value = value.AsArray[0];
                }
                else
                {
                    if (!value.IsDocument || value.AsDocument.Count != 1) throw new InvalidOperationException("document changed at " + depth);
                    if (value.AsDocument.TryGetValue("leaf", out var leaf)) return leaf.AsBoolean ? depth + 1 : throw new InvalidOperationException("leaf changed");
                    value = value["next"];
                }
            }
        }

        /// <summary>
        /// Run where the runtime reports a low stack, 128 KB on 64-bit. Asking for a thread of that size is not enough:
        /// glibc may hand out the larger stack of a thread that ended before.
        /// </summary>
        public static void RunWithLowStack(Action action) => RunAboveLowStack(0, action);

        /// <summary>Run with this much stack left before the runtime reports a low one.</summary>
        public static void RunAboveLowStack(int kilobytes, Action action) => RunWithStack(1024, () =>
        {
            var frames = 0;
            Descend(int.MaxValue, () => { }, ref frames);
            Descend(frames - kilobytes / FrameKilobytes, action, ref frames);
        });

        /// <summary>Run where every container is refused, see <see cref="RefuseContainers"/>.</summary>
        public static void RunWithoutStackToNest(Action action) => RunWithLowStack(() => RefuseContainers(action));

        /// <summary>Use up the stack left for recursion on a thread whose stack is low, then run the action.</summary>
        public static void RefuseContainers(Action action)
        {
            if (!NestingGuard.Enter()) throw new InvalidOperationException("The stack is not low.");
            try { UseReserve(action); }
            finally { NestingGuard.Exit(); }
        }

        private static void UseReserve(Action action) => UseStack(IntPtr.Size == 8 ? 36 : 18, action);

        /// <summary>Run with this much less stack.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void UseStack(int kilobytes, Action action)
        {
            Span<byte> used = stackalloc byte[kilobytes * 1024 + 1];
            used[0] = 0;
            action();
        }

        /// <summary>
        /// Run an action that fails. Returns how far below the first exception the lowest later one was thrown, in bytes.
        /// A throw in a catch block starts below the exception it handles, since that still uses its stack. The runtime
        /// itself does that <paramref name="wrapped"/> times. Fewer throws than expected mean that the path did not run.
        /// </summary>
        public static long StackBelowFirstThrow(Action failing, int wrapped = 0, int atLeast = 2)
        {
            var thread = Environment.CurrentManagedThreadId;
            var positions = new List<long>();
            EventHandler<FirstChanceExceptionEventArgs> thrown = (_, args) =>
            {
                if (Environment.CurrentManagedThreadId != thread) return;
                // files that are not there, and on .NET Framework the check for a low stack, are handled on the way
                if (positions.Count == 0 && args.Exception is IOException || args.Exception is InsufficientExecutionStackException) return;
                // so are the pages that no writer stored: a rebuild asks for them too, far above the refusal
                if (positions.Count == 0 && args.Exception is LiteException lite && lite.ErrorCode == LiteException.INVALID_DATAFILE_STATE) return;
                positions.Add(StackPosition());
            };
            AppDomain.CurrentDomain.FirstChanceException += thrown;
            try { failing(); }
            finally { AppDomain.CurrentDomain.FirstChanceException -= thrown; }

            if (positions.Count < atLeast) throw new InvalidOperationException("Only " + positions.Count + " exceptions were thrown.");
            var first = positions.Take(wrapped + 1).Min();
            return positions.Max(x => first - x);
        }

        /// <summary>
        /// The limit for <see cref="StackBelowFirstThrow"/>. Native AOT keeps 1.6 to 2.7 KB for each error that is thrown
        /// again while its catch block runs, other runtimes a few hundred bytes. The methods that the error has already
        /// left take far more, so the larger limit still finds them.
        /// </summary>
        public static long StackOfRethrows(int bytes)
        {
#if NETFRAMEWORK
            return bytes;
#else
            return RuntimeFeature.IsDynamicCodeSupported ? bytes : bytes + 5 * 1024;
#endif
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static unsafe long StackPosition()
        {
            byte here;
            return (long)&here;
        }

        private const int FrameKilobytes = 8;

        // Few large frames: each one costs time in the text of a stack trace.
        [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.NoOptimization)]
        private static void Descend(int limit, Action action, ref int frames)
        {
            Span<byte> frame = stackalloc byte[FrameKilobytes * 1024];
            frame[0] = 0;
            if (limit > 0 && NestingGuard.HasStack())
            {
                if (limit > int.MaxValue / 2) frames++;
                Descend(limit - 1, action, ref frames);
            }
            else action();
        }

        /// <summary>
        /// Run on a thread with at least this stack, so that the result does not depend on the test host. It may be up to
        /// four times as large, see <see cref="RunWithLowStack"/>.
        /// </summary>
        public static void RunWithStack(int kilobytes, Action action)
        {
            Exception error = null;
            var thread = new Thread(() =>
            {
                try { action(); }
                catch (Exception ex) { error = ex; }
            }, kilobytes * 1024);
            thread.Start();
            thread.Join();
            if (error != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
        }
    }
}
