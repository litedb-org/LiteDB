#if NET8_0_OR_GREATER
using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Tests;
using Xunit;

namespace LiteDB.Internals
{
    public class SharedRequestAdmission_Tests : IDisposable
    {
        private readonly string _directory = Path.Combine(SharedMappedDirectory.Root, "litedb-request-admission-" + Guid.NewGuid().ToString("N"));
        private string Filename => Path.Combine(_directory, "test.db");
        private bool _passed;
        public SharedRequestAdmission_Tests() => Directory.CreateDirectory(_directory);

        [Fact]
        public async Task Concurrent_processes_open_use_dispose_default_Shared_preserve_all_commits()
        {
            // Leave a valid Ready authority, as an abruptly lost participant does;
            // graceful final close retires it and is a different state transition.
            using (var seed = new MvccProcess("request-seed-hold", Filename, null))
            {
                await seed.Expect("ready");
                await seed.Kill();
            }
            await this.OpenUseDisposeBehindDms();
        }

        // The fixture as first written (failed on macOS and Windows with "Live
        // Shared authority is not Ready"): a graceful close retires the map, and
        // the DMS holder stands for a closer or forked child still leaving it.
        // The seed's close must retire the map before the DMS holder starts: with shared linger=0 its Dispose
        // does; with the default (linger on since S8) the seed lingers until LiteDatabase.ReleaseIdle retires it.
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task Concurrent_processes_open_use_dispose_behind_a_retired_map_and_a_departing_dms_holder(bool lingerOff)
        {
            var connection = new ConnectionString { Filename = Filename, Connection = ConnectionType.Shared };
            if (lingerOff) connection.SharedLinger = 0;
            using (var seed = new LiteDatabase(connection))
                seed.GetCollection("sentinel").Insert(new BsonDocument { ["_id"] = 1, ["value"] = "untouched" });
            if (!lingerOff) LiteDatabase.ReleaseIdle(Filename);
            await this.OpenUseDisposeBehindDms();
        }

        private async Task OpenUseDisposeBehindDms()
        {
            var workers = Enumerable.Range(0, 4).Select(id => new MvccProcess("request-open-loop", Filename, null, id.ToString())).ToArray();
            try
            {
                await Task.WhenAll(workers.Select(worker => worker.Expect("ready")));
                // Model a dead owner's OFD description still closing after its
                // bootstrap mutex was abandoned: constructors must wait for DMS.
                using (var owner = new MvccProcess("request-dms-hold", Filename + "-shm", null))
                {
                    await owner.Expect("ready");
                    foreach (var worker in workers) worker.Send("continue");
                    await Task.WhenAll(workers.Select(worker => worker.Expect("opening")));
                    await Task.Delay(300);
                    owner.Send("continue");
                    await owner.Finish();
                }
                await Task.WhenAll(workers.Select(async worker =>
                {
                    (await worker.ReadLine(TimeSpan.FromSeconds(100))).Should().Be("done");
                    await worker.Finish();
                }));
            }
            finally { foreach (var worker in workers) worker.Dispose(); }
            // Independent cold reopen verifies every acknowledged write and unrelated data.
            using (var db = new LiteDatabase(Filename))
            {
                db.GetCollection("requests").Count().Should().Be(160);
                for (var worker = 0; worker < 4; worker++)
                    for (var iteration = 0; iteration < 40; iteration++)
                        db.GetCollection("requests").FindById(worker * 1000 + iteration)["value"].AsString.Should().Be("worker:" + worker);
                db.GetCollection("sentinel").FindById(1)["value"].AsString.Should().Be("untouched");
            }
            _passed = true;
        }

        [Fact]
        public async Task Shared_Dms_waits_for_real_process_lock_release()
        {
            using var owner = new MvccProcess("request-dms-hold", Filename, null);
            await owner.Expect("ready");
            using var contender = new SharedRangeLocks(Filename);
            var attempt = Task.Run(() => contender.ShareDms());
            await Task.Delay(150);
            attempt.IsCompleted.Should().BeFalse("admission must wait while another process owns exclusive DMS");
            owner.Send("continue");
            await owner.Finish();
            await attempt.WaitAsync(TimeSpan.FromSeconds(5));
            using var probe = new SharedRangeLocks(Filename);
            probe.TryExclusiveDms().Should().BeFalse("successful admission must retain its shared lock");
            _passed = true;
        }

        [Fact]
        public async Task Dms_timeout_refuses_admission_and_remains_retryable()
        {
            using var owner = new MvccProcess("request-dms-hold", Filename, null);
            await owner.Expect("ready");
            using var contender = new SharedRangeLocks(Filename);
            Action blocked = () => contender.ShareDms(TimeSpan.FromMilliseconds(100));
            blocked.Should().Throw<TimeoutException>();
            contender.TryExclusiveDms().Should().BeFalse("timeout must not acquire or release the peer lock");
            owner.Send("continue");
            await owner.Finish();
            contender.ShareDms(TimeSpan.FromSeconds(5));
            using var probe = new SharedRangeLocks(Filename);
            probe.TryExclusiveDms().Should().BeFalse();
            _passed = true;
        }

        public void Dispose()
        {
            if (_passed) WindowsFileRelease.DeleteDirectory(_directory);
            else Console.Error.WriteLine("Preserved admission evidence: " + _directory);
        }
    }
}
#endif
