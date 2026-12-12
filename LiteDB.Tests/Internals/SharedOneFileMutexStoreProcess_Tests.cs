#if NET8_0_OR_GREATER
using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Tests;
using Xunit;
using Xunit.Abstractions;

namespace LiteDB.Internals
{
    /// <summary>
    /// B1-14-2 on the one-file (mapped) path, modelled on <see cref="SharedMutexStoreProcess_Tests"/>:
    /// a process whose named mutexes live in another store must still wait for the holder's
    /// transaction. The opener's first contested acquisition is the mapped open's validation, which
    /// takes the main mutex directly rather than through the turnstile, so it must take the Unix lock
    /// file too. On runtimes whose stores are not split the named mutex alone excludes; the probe
    /// reports which case ran.
    /// </summary>
    public class SharedOneFileMutexStoreProcess_Tests : IDisposable
    {
        private readonly ITestOutputHelper _output;
        private readonly string _directory = Path.Combine(Path.GetTempPath(), "litedb-onefile-mutex-store-" + Guid.NewGuid().ToString("N"));
        private string Filename => Path.Combine(_directory, "test.db");

        public SharedOneFileMutexStoreProcess_Tests(ITestOutputHelper output)
        {
            _output = output;
            Directory.CreateDirectory(_directory);
        }

        private string Store(string name)
        {
            var path = Path.Combine(_directory, name);
            Directory.CreateDirectory(path);
            return path;
        }

        [OneFileTheory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Processes_with_separate_mutex_stores_exclude_each_other(bool readOnly)
        {
            using (var seed = new LiteDatabase(new LiteEngine(new EngineSettings { Filename = this.Filename })))
                seed.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });
            var first = this.Store("store-a");
            var second = this.Store("store-b");

            using var holder = new MvccProcess("one-file-split-hold", this.Filename, null, mutexStore: first);
            await holder.Expect("ready");
            string store;
            using (var probe = new MvccProcess("one-file-split-probe", this.Filename, null, mutexStore: second))
            {
                store = await probe.ReadLine(TimeSpan.FromSeconds(20));
                _output.WriteLine("named mutex stores: " + store + " (runtime " + Environment.Version + ")");
                store.Should().BeOneOf("split", "shared");
                await probe.Expect("done");
                await probe.Finish();
            }

            using var opener = new MvccProcess(readOnly ? "one-file-split-read" : "one-file-split-write", this.Filename, null, mutexStore: second);
            await opener.Expect("opening");
            // With split stores the opener acquired its own named mutex and found the holder's lock
            // file held: real contention, not a slow start.
            if (store == "split") await opener.Expect("contended");
            var seen = opener.ReadLine(TimeSpan.FromSeconds(30));
            var early = await Task.WhenAny(seen, Task.Delay(TimeSpan.FromSeconds(1)));
            early.Should().NotBeSameAs(seen, "the holder's transaction owns the database in every mutex store");

            holder.Send("continue");
            await holder.Expect("done");
            await holder.Finish();
            (await seen).Should().Be(readOnly ? "1,2" : "1,2,3", "the opener ran only after the holder committed");
            await opener.Finish();

            using var engine = new SharedEngine(new EngineSettings { Filename = this.Filename, SharedOneFile = true });
            engine.Query("docs", new Query()).ToEnumerable().Select(d => d["_id"].AsInt32)
                .Should().BeEquivalentTo(readOnly ? new[] { 1, 2 } : new[] { 1, 2, 3 });
        }

        public void Dispose()
        {
            try { Directory.Delete(_directory, true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
#endif
