using System;
using System.IO;
using System.Reflection;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Tests.Utils;
using Xunit;

namespace LiteDB.Tests.Issues
{
    public class Issue3096_Tests
    {
        [Fact]
        public void SharedEngine_Dispose_Runs_Remaining_Cleanup_When_A_Step_Throws()
        {
            using var file = new TempFile();
            var engine = new SharedEngine(new EngineSettings { Filename = file.Filename });
            var db = new LiteDatabase(engine);

            for (var id = 1; id <= 3; id++)
            {
                db.GetCollection("rows").Insert(new BsonDocument { ["_id"] = id });
                db.GetCollection("rows").Count();
            }

            using (var r = db.GetCollection("rows").Find(Query.All()).GetEnumerator())
            {
                r.MoveNext();
                db.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 10 });
            }

            // Replace _readers._slots._lease with a FileStream whose Dispose throws.
            var readersField = typeof(SharedEngine).GetField("_readers", BindingFlags.Instance | BindingFlags.NonPublic);
            var readers = readersField.GetValue(engine);
            var slotsField = readers.GetType().GetField("_slots", BindingFlags.Instance | BindingFlags.NonPublic);
            var slots = slotsField.GetValue(readers);
            var leaseField = slots.GetType().GetField("_lease", BindingFlags.Instance | BindingFlags.NonPublic);
            var originalLease = (FileStream)leaseField.GetValue(slots);
            var standInPath = Path.Combine(Path.GetDirectoryName(file.Filename), "standin-" + Guid.NewGuid().ToString("n") + ".lease");
            var throwingLease = new ThrowingFileStream(standInPath);
            leaseField.SetValue(slots, throwingLease);
            originalLease.Dispose();

            Action act = () => db.Dispose();
            act.Should().Throw<IOException>().WithMessage("simulated close failure");

            // A second Dispose is a no-op and does not throw.
            db.Dispose();

#if NET8_0_OR_GREATER
            // Mapped coordination was still disposed despite the earlier failure.
            var coordinationField = typeof(SharedEngine).GetField("_coordination", BindingFlags.Instance | BindingFlags.NonPublic);
            coordinationField.GetValue(engine).Should().BeNull();
#endif
        }

        private sealed class ThrowingFileStream : FileStream
        {
            public ThrowingFileStream(string path)
                : base(path, FileMode.OpenOrCreate, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)
            {
            }

            protected override void Dispose(bool disposing)
            {
                base.Dispose(disposing);
                if (disposing) throw new IOException("simulated close failure");
            }
        }
    }
}
