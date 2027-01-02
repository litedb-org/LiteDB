#if NETSTANDARD2_0
using System;
using System.Buffers;

namespace LiteDB.Utils
{
    /// <summary>
    /// .NET Framework loads an assembly when the first method that needs it runs. Thread.Interrupt can end that
    /// load with a FileLoadException, which is an IOException: in the middle of a checkpoint or a commit the
    /// engine takes it for a failed file and stops. So the open loads the assemblies of spans and pools.
    /// </summary>
    internal static class SpanAssemblies
    {
        private static bool _loaded;

        internal static void Load()
        {
            if (_loaded) return;
            var bytes = ArrayPool<byte>.Shared.Rent(16);
            // Compares with System.Numerics.Vectors.
            var equal = bytes.AsSpan().SequenceEqual(bytes);
            ArrayPool<byte>.Shared.Return(bytes);
            _loaded = equal;
        }
    }
}
#endif
