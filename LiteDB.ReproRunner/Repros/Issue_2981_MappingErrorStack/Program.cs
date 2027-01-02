using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using LiteDB;
using LiteDB.ReproRunner.Shared;
using LiteDB.ReproRunner.Shared.Messaging;

namespace Issue_2981_MappingErrorStack;

/// <summary>
/// A mapping error is thrown while the stack that throwing the original error took is still in use. Below many
/// nested documents that ended the process on Windows, although the mapper keeps stack free for the error. The repro
/// measures the stack between the two throws, so it gives the same result on every platform: exit 0 when the second
/// one starts far below the first, exit 10 when it reuses the stack. Any other outcome exits 2.
/// </summary>
internal static class Program
{
    private static int Main()
    {
        var host = ReproHostClient.CreateDefault();
        ReproConfigurationReporter.SendConfiguration(host);

        try
        {
            var reproduced = Reproduce();
            host.SendResult(reproduced, reproduced ? "The bug reproduced." : "The bug did not reproduce.");
            Console.WriteLine(reproduced ? "REPRODUCED: the second error is thrown below the first." : "FIXED: the second error reuses the stack of the first.");
            return reproduced ? 0 : 10;
        }
        catch (Exception error)
        {
            host.SendResult(false, "The repro failed.", new { Exception = error.ToString() });
            Console.Error.WriteLine(error);
            return 2;
        }
    }

    private sealed class Row { public bool Flag { get; set; } }

    /// <summary>Returns true only when the mapping error is thrown several KB below the original error.</summary>
    private static bool Reproduce()
    {
        // A text in a Boolean member: the setter throws an InvalidCastException, which the mapper describes.
        var mapper = new BsonMapper();
        var document = new BsonDocument { ["_id"] = 1, ["Flag"] = "text" };
        Map(mapper, document);

        var positions = new List<long>();
        EventHandler<FirstChanceExceptionEventArgs> thrown = (_, _) => positions.Add(StackPosition());
        AppDomain.CurrentDomain.FirstChanceException += thrown;
        try { Map(mapper, document); }
        finally { AppDomain.CurrentDomain.FirstChanceException -= thrown; }

        if (positions.Count != 2) throw new InvalidOperationException("Expected two exceptions, saw " + positions.Count + ".");
        var distance = positions[0] - positions[1];
        Console.WriteLine("The mapping error was thrown " + distance + " bytes below the original error.");
        return distance > 4096;
    }

    private static void Map(BsonMapper mapper, BsonDocument document)
    {
        try
        {
            mapper.Deserialize<Row>(document);
        }
        catch (LiteException error) when (error.InnerException is InvalidCastException)
        {
            return;
        }
        throw new InvalidOperationException("The document was mapped.");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long StackPosition()
    {
        byte here = 0;
        return Unsafe.ByteOffset(ref Unsafe.NullRef<byte>(), ref here);
    }
}
