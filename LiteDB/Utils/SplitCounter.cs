using System.Threading;

namespace LiteDB.Utils
{
    /// <summary>
    /// An exact count of up to 2^62, kept in two 32-bit numbers. A 32-bit process does not align a 64-bit number, and
    /// an atomic operation on one that lies across two cache lines is up to thousands of times slower.
    /// </summary>
    internal struct SplitCounter
    {
        // _high counts the steps of 2^31 that _low has passed. So the last bit of _high equals the top bit of _low,
        // except while a step is being carried.
        private int _low;
        private int _high;

        internal void Increment()
        {
            if ((Interlocked.Increment(ref _low) & int.MaxValue) == 0) Interlocked.Increment(ref _high);
        }

        /// <summary>The count at the moment <c>_low</c> is read, also while another thread carries. It never goes back.</summary>
        internal long Value
        {
            get
            {
                long steps = Volatile.Read(ref _high); // first, so that _low is never older
                var low = Volatile.Read(ref _low);
                if ((steps & 1) != (low < 0 ? 1 : 0)) steps++; // this step is not in _high yet
                return (steps << 31) + (low & int.MaxValue);
            }
        }
    }
}
