using System;
using System.Runtime.CompilerServices;
using FluentAssertions;
using Xunit;

namespace LiteDB.Tests.Utils
{
    public class NestingGuard_Tests
    {
        // More would leave too little for a throw on Windows, less would refuse ordinary documents on small stacks.
        [Fact]
        public void Recursion_is_refused_after_a_quarter_of_the_low_stack()
        {
            NestedDocuments.RunWithStack(1024, () =>
            {
                var levels = 0;
                Assert.Throws<LiteException>(() => Descend(ref levels)).ErrorCode.Should().Be(LiteException.DOCUMENT_MAX_DEPTH);
                levels.Should().BeInRange(IntPtr.Size == 8 ? 20 : 10, IntPtr.Size == 8 ? 33 : 17);
            });
        }

        [Fact]
        public void Only_the_wrapper_of_the_runtime_is_removed_from_a_refusal()
        {
            var refusal = LiteException.DocumentNestingStack();
            var wrapper = new InvalidOperationException("sort", refusal);
            var derived = new ObjectDisposedException("caller", refusal);
            var other = new InvalidOperationException("sort", new LiteException(0, "other"));

            NestingGuard.Capture(wrapper).SourceException.Should().BeSameAs(refusal);
            NestingGuard.Capture(derived).SourceException.Should().BeSameAs(derived);
            NestingGuard.Capture(other).SourceException.Should().BeSameAs(other);
        }

        // counts the levels of 1 KB, plus the frame itself, that are entered while the stack is low
        [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.NoOptimization)]
        private static void Descend(ref int levels)
        {
            Span<byte> frame = stackalloc byte[1024];
            frame[0] = 0;
            var low = !NestingGuard.HasStack();
            var first = NestingGuard.Enter();
            try
            {
                if (low) levels++;
                Descend(ref levels);
            }
            finally
            {
                if (first) NestingGuard.Exit();
            }
        }
    }
}
