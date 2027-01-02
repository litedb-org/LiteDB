using System;
using System.IO;
using System.Reflection;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Engine
{
    /// <summary>A read that stops the core of a Shared connection: the next page that it takes from the disk fails.</summary>
    internal static class StoppedReads
    {
        internal const string Message = "read stopped the core";

        internal static LiteEngine Core(SharedEngine engine) =>
            (LiteEngine)typeof(SharedEngine).GetField("_engine", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(engine);

        internal static Exception Stop(SharedEngine engine, IBsonDataReader reader, string message = Message)
        {
            var core = Core(engine);
            core.SimulateDiskReadFail = _ => throw new IOException(message);
            try { return Record.Exception(() => { while (reader.Read()) { } }); }
            finally { core.SimulateDiskReadFail = null; }
        }
    }
}
