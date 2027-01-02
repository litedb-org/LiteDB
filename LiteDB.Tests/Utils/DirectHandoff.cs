#nullable enable
using System;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Threading;
using LiteDB.Client.Direct;
using LiteDB.Client.Shared;

namespace LiteDB.Tests
{
    /// <summary>
    /// Forces the race of a Direct open with the last close of the same file in one process: the open has taken its
    /// admission and waits in front of the host registry until the close has finished.
    /// </summary>
    internal static class DirectHandoff
    {
        private static readonly TimeSpan Limit = TimeSpan.FromSeconds(20);

        internal static LiteDatabase Open(ConnectionString next, Action close)
        {
            var filename = DatabaseFileIdentity.CanonicalPath(next.Filename);
            LiteDatabase? opened = null;
            ExceptionDispatchInfo? failure = null;
            using var admitted = new ManualResetEventSlim();
            using var closed = new ManualResetEventSlim();
            var opener = new Thread(() =>
            {
                try { opened = new LiteDatabase(next); }
                catch (Exception error) { failure = ExceptionDispatchInfo.Capture(error); }
                finally { admitted.Set(); }
            }) { IsBackground = true };
            DirectProcessHost.BeforeHostRegistry = path =>
            {
                if (path != filename || Thread.CurrentThread != opener || admitted.IsSet) return;
                admitted.Set();
                if (!closed.Wait(Limit)) throw new TimeoutException("The close did not finish.");
            };
            try
            {
                opener.Start();
                if (!admitted.Wait(Limit)) throw new TimeoutException("The open did not reach the host registry.");
                close();
            }
            finally
            {
                closed.Set();
                if (!opener.Join(Limit)) throw new TimeoutException("The open did not return.");
                DirectProcessHost.BeforeHostRegistry = null;
            }
            failure?.Throw();
            return opened!;
        }
    }
}
