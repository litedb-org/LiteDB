using System;
using System.Runtime.CompilerServices;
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
        public static void RunWithLowStack(Action action) => RunWithStack(1024, () => Descend(action));

        [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.NoOptimization)]
        private static void Descend(Action action)
        {
            // few large frames: each one costs time in the text of a stack trace
            Span<byte> frame = stackalloc byte[8 * 1024];
            frame[0] = 0;
            if (NestingGuard.HasStack()) Descend(action);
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
