using System;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;

/// <summary>Runs one check in a process of its own and reports a failed assembly load by exit code 3.</summary>
internal static class LoadedLibrary
{
    private const string Token = "4ee40123013c9f27";

    public static int Run(Action<string> check)
    {
        var file = Path.Combine(Path.GetTempPath(), "litedb-strong-name-" + Guid.NewGuid().ToString("N") + ".db");
        try
        {
            check(file);
            RequireVersion6();
            return 0;
        }
        catch (FileLoadException e)
        {
            Console.WriteLine($"FileLoadException: {e.FileName}");
            Console.WriteLine(e.Message);
            return 3;
        }
        finally
        {
            foreach (var path in new[] { file, file.Replace(".db", "-log.db") }) File.Delete(path);
        }
    }

    public static void Require(bool condition, string what)
    {
        if (!condition) throw new InvalidOperationException("Check failed: " + what);
        Console.WriteLine("ok: " + what);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void RequireVersion6()
    {
        var loaded = AppDomain.CurrentDomain.GetAssemblies().Where(x => x.GetName().Name == "LiteDB").ToArray();
        Require(loaded.Length == 1, "one LiteDB assembly is loaded");
        var name = loaded[0].GetName();
        Require(name.Version == new Version(6, 0, 0, 0), "its version is " + name.Version);
        Require(string.Concat(name.GetPublicKeyToken().Select(x => x.ToString("x2"))) == Token, "its token is " + Token);
    }
}
