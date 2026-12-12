#if !NETFRAMEWORK
using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;
using Xunit.Abstractions;

namespace LiteDB.Internals
{
    /// <summary>
    /// B1-14-2 across processes: two Shared processes whose runtimes keep named mutexes in
    /// different stores (another account, a private /tmp container, or here a different
    /// $XDG_RUNTIME_DIR/$TMPDIR on runtimes that scope mutexes per user) must still serialize
    /// writers. On older runtimes the stores are not split and the named mutex alone excludes;
    /// the probe reports which case ran.
    /// </summary>
    public class SharedMutexStoreProcess_Tests : IDisposable
    {
        private readonly ITestOutputHelper _output;
        private readonly string _directory = Path.Combine(Path.GetTempPath(), "litedb-mutex-store-" + Guid.NewGuid().ToString("N"));
        private string Filename => Path.Combine(_directory, "test.db");

        public SharedMutexStoreProcess_Tests(ITestOutputHelper output)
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

        [Fact]
        public async Task Processes_with_separate_mutex_stores_serialize_writers()
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return;
            // The lease-file path, as the followup-split children (SharedOneFileMutexStoreProcess_Tests: one-file).
            using (var seed = new SharedEngine(new EngineSettings { Filename = this.Filename, SharedOneFile = false }))
                seed.Insert("docs", new[] { new BsonDocument { ["_id"] = 1 } }, BsonAutoId.Int32);
            var first = this.Store("store-a");
            var second = this.Store("store-b");

            using var holder = new MvccProcess("followup-split-hold", this.Filename, null, mutexStore: first);
            await holder.Expect("ready");
            string store;
            using (var probe = new MvccProcess("followup-split-probe", this.Filename, null, mutexStore: second))
            {
                store = await probe.ReadLine(TimeSpan.FromSeconds(20));
                _output.WriteLine("named mutex stores: " + store + " (runtime " + Environment.Version + ")");
                store.Should().BeOneOf("split", "shared");
                await probe.Expect("done");
                await probe.Finish();
            }

            using var writer = new MvccProcess("followup-split-write", this.Filename, null, mutexStore: second);
            // Contention first: the writer reached the database mutex, and with split stores it
            // acquired its own named mutex and found the holder's lock file held.
            await writer.Expect("waiting");
            if (store == "split") await writer.Expect("contended");
            var written = writer.ReadLine(TimeSpan.FromSeconds(30));
            var early = await Task.WhenAny(written, Task.Delay(TimeSpan.FromSeconds(1)));
            early.Should().NotBeSameAs(written, "the holder's transaction owns the database in every mutex store");

            holder.Send("continue");
            await holder.Expect("done");
            await holder.Finish();
            (await written).Should().Be("done");
            await writer.Finish();

            using var engine = new SharedEngine(new EngineSettings { Filename = this.Filename, SharedOneFile = false });
            engine.Query("docs", new Query()).ToEnumerable().Select(d => d["_id"].AsInt32)
                .Should().BeEquivalentTo(new[] { 1, 2, 3 });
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
