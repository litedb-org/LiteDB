#if NET8_0_OR_GREATER
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Internals;
using Xunit;

namespace LiteDB.Tests.Regressions
{
    public partial class LegacyLogFirstOpen_Tests
    {
        public static TheoryData<string, bool, Mode, string> Kills()
        {
            var data = new TheoryData<string, bool, Mode, string>();
            // Copying the log into the data file, before the log is emptied, and the commit of the conversion.
            foreach (var stage in new[] { "checkpoint-before-page-write", "checkpoint-after-data-flush", "checkpoint-after-clear", "wal-before-durable-flush" })
            foreach (var mode in new[] { Mode.Direct, Mode.DefaultShared, Mode.TwoFileShared })
            {
                data.Add("5.0.6", false, mode, stage);
                data.Add("5.0.21", true, mode, stage);
            }
            return data;
        }

        /// <summary>The process that opens the database first is killed; the next open has the whole log.</summary>
        [OneFileTheory]
        [MemberData(nameof(Kills))]
        public async Task A_process_killed_during_the_first_open_loses_nothing_of_the_log(string version, bool encrypted, Mode mode, string stage)
        {
            using var file = new LegacyLogPair(version, encrypted);
            var suffix = mode == Mode.Direct ? "-direct" : mode == Mode.TwoFileShared ? "-lease" : "";
            using (var child = new MvccProcess("legacy-conversion-cut" + suffix, file.Filename, file.Password, stage))
            {
                await child.Expect("ready");
                await child.Kill();
            }
            foreach (var next in new[] { mode, Mode.Direct, Mode.DefaultShared, Mode.TwoFileShared })
            {
                using var db = file.Open(next);
                LegacyLogContent.Read(db).Should().Equal(LegacyLogContent.Expected(), "opened with {0} after a death at {1}", next, stage);
            }
        }
    }
}
#endif
