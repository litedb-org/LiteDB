#if NET8_0_OR_GREATER
using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using LiteDB.Tests;
using Xunit;

namespace LiteDB.Internals
{
    // Review findings 1 and 7 of #3146: a first opener is provably alone, so the coordination file it
    // finds is only leftover state. Whatever a move, a copy, a rekey or another build left is reset.
    [Collection("SharedOneFilePublication")]
    public class SharedOneFileLeftover_Tests : IDisposable
    {
        private readonly string _root = Path.Combine(SharedMappedDirectory.Root, "litedb-leftover-" + Guid.NewGuid().ToString("N"));
        private string Before => Path.Combine(_root, "before");
        private string After => Path.Combine(_root, "after");
        private string Filename => Path.Combine(Before, "t.db");

        public SharedOneFileLeftover_Tests() { Directory.CreateDirectory(Before); }

        private static LiteDatabase Open(string file, string more = null) =>
            new LiteDatabase("filename=" + file + ";connection=shared;shared linger=0;" + more);

        private static void Insert(LiteDatabase db, int id) =>
            db.GetCollection("a").Insert(new BsonDocument { ["_id"] = id, ["text"] = new string('x', 9000) });

        private static int[] Ids(LiteDatabase db) => db.GetCollection("a").FindAll().Select(x => x["_id"].AsInt32).ToArray();

        private static void CopyTo(string from, string to)
        {
            Directory.CreateDirectory(to);
            // The empty lock file is held by an open original, and a new one is created when missing.
            foreach (var file in Directory.GetFiles(from).Where(file => !file.EndsWith("-lock", StringComparison.Ordinal)))
                File.WriteAllBytes(Path.Combine(to, Path.GetFileName(file)), MappedPlatformTestNative.ReadAllBytes(file));
        }

        [OneFileTheory]
        [InlineData(false)]
        [InlineData(true)]
        public void Closed_database_opens_after_its_folder_was_moved_or_copied(bool copy)
        {
            using (var db = Open(Filename)) Insert(db, 1);
            File.Exists(Filename + "-shm").Should().BeTrue("the coordination file stays after closing");
            if (copy) CopyTo(Before, After);
            else Directory.Move(Before, After);
            for (var id = 2; id < 4; id++)
            {
                using var moved = Open(Path.Combine(After, "t.db"));
                Insert(moved, id);
                Ids(moved).Should().Equal(Enumerable.Range(1, id));
            }
            if (!copy) return;
            using var original = Open(Filename);
            Ids(original).Should().Equal(1);
        }

        // The commit is only in the log of the copied folder: the reset must not hide it.
        [OneFileFact]
        public void Copy_of_an_open_database_keeps_logged_commits_and_does_not_disturb_the_original()
        {
            using var original = Open(Filename);
            Insert(original, 1);
            Insert(original, 2);
            new FileInfo(FileHelper.GetLogFile(Filename)).Length.Should().BeGreaterThan(0, "the commits are still in the log");
            CopyTo(Before, After);
            using var copy = Open(Path.Combine(After, "t.db"));
            Ids(copy).Should().Equal(1, 2);
            Insert(copy, 3);
            Insert(original, 4);
            Ids(copy).Should().Equal(1, 2, 3);
            Ids(original).Should().Equal(1, 2, 4);
            using var peer = Open(Filename);
            Ids(peer).Should().Equal(1, 2, 4);
        }

        [OneFileFact]
        public async Task Folder_of_a_killed_process_opens_after_it_was_moved()
        {
            using (var db = Open(Filename))
            {
                Insert(db, 1);
                db.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1, ["value"] = "acknowledged" }); // the child checks it
            }
            using (var child = new MvccProcess("one-file-bootstrap-cut", Filename, null, "claimed"))
            {
                await child.Expect("ready");
                await child.Kill();
            }
            Directory.Move(Before, After);
            using var moved = Open(Path.Combine(After, "t.db"));
            Ids(moved).Should().Equal(1);
        }

        [OneFileFact]
        public void Another_mutex_name_strategy_opens_once_nobody_is_attached()
        {
            LiteDatabase Sha1() => new LiteDatabase(new SharedEngine(new EngineSettings
            { Filename = Filename, SharedMode = true, SharedMutexNameStrategy = SharedMutexNameStrategy.Sha1Hash, SharedLinger = 0 }));
            using (var db = Open(Filename)) Insert(db, 1);
            using (var db = Sha1()) Ids(db).Should().Equal(1);
            using (var db = Open(Filename)) Ids(db).Should().Equal(1);
        }

        // Unix mutex names ignore the case of the path, as in 5.0.21, so a copy in a folder that differs
        // only in case shares the writer mutex of the original. Neither may keep the other out.
        [LinuxFutexFact]
        public void Copy_in_a_folder_that_differs_only_in_case_works_beside_the_open_original()
        {
            using var original = Open(Filename);
            Insert(original, 1);
            var twin = Path.Combine(_root, "BEFORE");
            CopyTo(Before, twin);
            using var copy = Open(Path.Combine(twin, "t.db"));
            for (var id = 2; id < 6; id++) { Insert(copy, id); Insert(original, id * 10); }
            Ids(copy).Should().Equal(1, 2, 3, 4, 5);
            Ids(original).Should().Equal(1, 20, 30, 40, 50);
        }

        // A power loss inside a rekey: the first page is the new one (or half of a cleared one) and
        // the second page still the old one. Finding 7.
        [OneFileTheory]
        [InlineData(false)]
        [InlineData(true)]
        public void Interrupted_rekey_is_reset(bool interruptedClear)
        {
            using var files = new SharedOneFilePublicationFixture();
            byte[] before, after;
            using (var engine = new SharedEngine(files.Settings))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                before = engine.MappedReaderTable.Authority.Header.Bytes.ToArray();
                db.Rebuild();
                after = engine.MappedReaderTable.Authority.Header.Bytes.ToArray();
            }
            after.Should().NotEqual(before);
            var first = interruptedClear ? before.ToArray() : after;
            if (interruptedClear) Array.Clear(first, 0, 64);
            Put(files.Filename + "-shm", first, before);
            using var recovered = new SharedEngine(files.Settings);
            using var read = new LiteDatabase(recovered, disposeOnClose: false);
            SharedOneFilePublicationFixture.Verify(read, 0);
        }

        [OneFileTheory]
        [InlineData(8, 1)]    // an older ABI major
        [InlineData(12, 128)] // another envelope size
        [InlineData(56, 1)]   // optional capabilities
        [InlineData(144, 1)]  // reserved bytes
        [InlineData(24, -1)]  // no usable process capacity
        [InlineData(112, 7)]  // another path or strategy
        public void Fields_of_another_build_are_reset_when_nobody_is_attached(int offset, int value)
        {
            byte[] changed;
            using (var db = Open(Filename)) Insert(db, 1);
            changed = Head();
            BitConverter.GetBytes(value).CopyTo(changed, offset);
            Rehash(changed);
            Put(Filename + "-shm", changed, changed);
            using var opened = Open(Filename);
            Ids(opened).Should().Equal(1);
            Head().Should().NotEqual(changed);
        }

        [OneFileTheory]
        [InlineData("sqlite")]
        [InlineData("database")]
        [InlineData("text")]
        [InlineData("newer-major")]
        public void File_that_no_build_of_this_abi_wrote_is_refused_and_kept(string kind)
        {
            using (var db = Open(Filename)) Insert(db, 1);
            var shm = Filename + "-shm";
            var header = Head();
            switch (kind)
            {
                case "sqlite":
                    var index = new byte[32768];
                    BitConverter.GetBytes(3007000).CopyTo(index, 0);
                    File.WriteAllBytes(shm, index);
                    break;
                case "database": File.Copy(Filename, shm, true); break;
                case "text": File.WriteAllBytes(shm, Encoding.UTF8.GetBytes("notes")); break;
                default:
                    BitConverter.GetBytes(SharedMemoryLayout.Major + 1).CopyTo(header, 8);
                    Rehash(header);
                    Put(shm, header, header);
                    break;
            }
            var content = File.ReadAllBytes(shm);
            var data = File.ReadAllBytes(Filename);
            for (var repeat = 0; repeat < 2; repeat++)
            {
                Action open = () => { using var db = Open(Filename); };
                open.Should().Throw<IOException>().WithMessage(kind == "newer-major"
                    ? "*t.db-shm*newer LiteDB version*-log*" : "*t.db-shm*not a Shared coordination file*-log*");
                File.ReadAllBytes(shm).Should().Equal(content);
                File.ReadAllBytes(Filename).Should().Equal(data);
            }
            // The remedy that the message names.
            File.Delete(shm);
            using var opened = Open(Filename);
            Ids(opened).Should().Equal(1);
        }

        private byte[] Head() => MappedPlatformTestNative.ReadAllBytes(Filename + "-shm").Take(SharedMemoryLayout.EnvelopeBytes).ToArray();

        private static void Rehash(byte[] header) => SharedMemoryEnvelope.Hash(header.Take(SharedMemoryEnvelope.HashOffset).ToArray())
            .CopyTo(header, SharedMemoryEnvelope.HashOffset);

        private static void Put(string shm, byte[] a, byte[] b)
        {
            using var file = new FileStream(shm, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
            file.Write(a, 0, a.Length);
            file.Position = SharedMemoryLayout.Page;
            file.Write(b, 0, b.Length);
        }

        public void Dispose()
        {
            WindowsFileRelease.DeleteDirectory(_root);
        }
    }
}
#endif
