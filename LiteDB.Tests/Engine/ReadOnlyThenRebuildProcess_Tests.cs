#if !NETFRAMEWORK
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Internals;
using Xunit;

namespace LiteDB.Tests.Engine
{
    public partial class ReadOnlyThenRebuild_Tests
    {
        /// <summary>
        /// While the locks move to the writable connection's descriptor, another process finds each of them taken.
        /// It asks before every single lock that the joining connection takes, so a moment without one is seen
        /// each time and not by luck.
        /// </summary>
        [Theory]
        [InlineData(Mode.DefaultShared)]
        [InlineData(Mode.TwoFileShared)]
        public async Task Another_process_finds_every_native_lock_taken_while_a_writable_connection_joins(Mode mode)
        {
            using var file = Create();
            using var reading = new LiteDatabase(Connection(file.Filename, mode, readOnly: true));
            reading.GetCollection("rows").Count().Should().Be(400);
            using var other = new MvccProcess("lock-query", file.Filename, null);
            // One lock file for the folder is always open for writing: nothing moves.
            if (await other.ReadLine(TimeSpan.FromSeconds(30)) == "folder") return;
            string Held()
            {
                other.Send("query");
                return other.ReadLine(TimeSpan.FromSeconds(30)).GetAwaiter().GetResult();
            }
            var before = Held();
            before.Should().Contain("1");
            var during = new List<string>();
            var canonical = DatabaseFileIdentity.CanonicalPath(file.Filename);
            SharedCoordinationFile.CreationStage = (path, stage) =>
            {
                if (stage == "mode-shared-lock" && path == canonical) during.Add(Held());
            };
            LiteDatabase writing;
            try { writing = new LiteDatabase(Connection(file.Filename, mode, readOnly: false)); }
            finally { SharedCoordinationFile.CreationStage = null; }
            using (writing)
            {
                during.Add(Held());
                // Windows needs no write access for its locks, so they stay where they are.
                if (!DatabaseFileIdentity.Windows) during.Count.Should().BeGreaterThan(before.Count(x => x == '1'), "each lock is taken again");
                foreach (var held in during)
                    held.Zip(before, (now, then) => now == '1' || then == '0').Should().OnlyContain(kept => kept, "{0} was held, now {1}", before, held);
            }
            other.Send("end");
            await other.Finish();
        }
    }
}
#endif
