using FluentAssertions;
using LiteDB.Tests.Issues;
using Xunit;

namespace LiteDB.Tests.Engine
{
    public partial class LegacyConversionOpenReader_Tests
    {
        /// <summary>
        /// The final close of a writable connection would convert the 5.x file, but a result is still open. It leaves both
        /// files for the next open. Nothing failed, so it reports no failed close (#3047).
        /// </summary>
        [Fact]
        public void Dispose_beside_an_open_reader_leaves_the_conversion_and_reports_nothing()
        {
            using var file = Extract(null, withLog: true, out var data, out var log);
            using var events = new Issue3047FailedClose_Tests.CloseEvents(file.Filename);
            using var reading = new LiteDatabase(Connection(file.Filename, null, Mode.TwoFileShared, readOnly: true));
            using (var rows = reading.GetCollection("rows").FindAll().GetEnumerator())
            {
                rows.MoveNext().Should().BeTrue();
                new LiteDatabase(Connection(file.Filename, null, Mode.TwoFileShared, readOnly: false)).Dispose();
                Read(file.Filename).Should().Equal(data);
                Read(FileHelper.GetLogFile(file.Filename)).Should().Equal(log);
            }
            events.All.Should().BeEmpty();
        }
    }
}
