using System;

namespace LiteDB.Engine
{
    internal sealed partial class VectorIndexService
    {
#if DEBUG || TESTING
        internal static Func<Random> LevelRandomFactory;

        // Oracle self-tests switch off the neighbour repair of a delete to
        // produce the defect the oracle exists to catch.
        internal static bool SkipNeighborRepair;
#endif

        // One generator for the process, used under its own lock. A service
        // lives for one engine call and draws only the first values of its
        // generator; on .NET Framework generators created within one clock tick
        // share a seed, so single inserts in quick succession all got the same
        // level and the graph lost its hierarchy.
        private static readonly Random SharedLevelRandom = new Random(Guid.NewGuid().GetHashCode());

        private static Random CreateLevelRandom()
        {
#if DEBUG || TESTING
            return LevelRandomFactory?.Invoke() ?? SharedLevelRandom;
#else
            return SharedLevelRandom;
#endif
        }
    }
}
