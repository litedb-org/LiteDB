using System.IO;
using System.Linq;
using LiteDB.Engine;
using Xunit;
using FluentAssertions;
using static LiteDB.Constants;

namespace LiteDB.Tests.Engine
{
    public partial class StreamFullDisk_Tests
    {
        /// <summary>
        /// Nothing can take back the part of a page that a full disk left at the end of a stream without
        /// SetLength. The next open refused the database because of it, although no data was lost.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_stream_that_cannot_shrink_opens_again_after_a_full_disk(bool encrypted)
        {
            var password = encrypted ? Password : null;
            var original = Create(password);
            var parts = 0;
            for (var space = original.Length; space < original.Length + 12 * Step; space += Step)
            {
                using var storage = new LimitedStream(original) { Space = space, CannotShrink = true };
                var saved = 0;
                using (var db = Open(storage, password))
                {
                    var failure = Record.Exception(() =>
                    {
                        for (var id = 1001; id < 1100; id++, saved++) db.GetCollection("rows").Insert(Row(id));
                    });
                    failure.Should().BeAssignableTo<IOException>();
                }
                if (storage.Length % PAGE_SIZE != 0) parts++;
                Reopened(storage, storage, password).Should().Equal(Expected(saved), "{0} bytes were available", space);
            }
            parts.Should().BePositive();
        }
    }
}
