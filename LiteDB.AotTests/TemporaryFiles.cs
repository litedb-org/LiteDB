using System;
using System.IO;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace LiteDB.AotTests;

/// <summary>
/// One temporary directory for the whole run. The engine creates more files beside a database than the tests
/// know (log, admission locks), so the end of the run removes the directory with everything in it.
/// </summary>
[TestClass]
public static class TemporaryFiles
{
    private static readonly string Root = Directory.CreateDirectory(
        Path.Combine(Path.GetTempPath(), $"litedb-aot-tests-{Guid.NewGuid():N}")).FullName;

    internal static string NewDatabasePath() => Path.Combine(Root, $"{Guid.NewGuid():N}.db");

    [AssemblyCleanup]
    public static void Delete() => Directory.Delete(Root, recursive: true);
}
