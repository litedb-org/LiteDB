using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Tests.Mapper;
using Xunit;

namespace LiteDB.Tests.QueryTest
{
    /// <summary>
    /// A query reads the fields of its filter from the stored bytes or from the document. Both must judge a damaged
    /// field alike, because which of the two reads a row depends on the rows before it.
    /// </summary>
    public class DamagedFilterField_Tests
    {
        private const long MaxDate = 253402300800000L;
        private const long MinDate = -62135596800000L;
        private static readonly DateTime _marker = new DateTime(2031, 3, 4, 5, 6, 7, 89, DateTimeKind.Utc);

        /// <summary>Change stored bytes behind the back of the database, keeping the checksums of the pages valid.</summary>
        internal static void Patch(string filename, byte[] stored, byte[] replacement)
        {
            replacement.Length.Should().Be(stored.Length);
            var bytes = File.ReadAllBytes(filename);
            var found = 0;
            for (var i = 0; i <= bytes.Length - stored.Length; i++)
            {
                if (!bytes.AsSpan(i, stored.Length).SequenceEqual(stored)) continue;
                replacement.CopyTo(bytes, i);
                PageChecksum.Write(new BufferSlice(bytes, i / Constants.PAGE_SIZE * Constants.PAGE_SIZE, Constants.PAGE_SIZE));
                found++;
            }
            found.Should().BeGreaterThan(0);
            File.WriteAllBytes(filename, bytes);
        }

        private static LiteDatabase Open(TempFile file) =>
            new LiteDatabase(new ConnectionString { Filename = file.Filename, CompactStorage = CompactStorageMode.Legacy }, ReadRecord.Mapper(true));

        private static void Create(TempFile file, Action<int, BsonDocument> change)
        {
            using var db = Open(file);
            db.GetCollection("records").Insert(Enumerable.Range(1, 90).Select(id =>
            {
                var document = ReadRecord.Serialize(ReadRecord.Create(id), default);
                change(id, document);
                return document;
            }));
            db.Checkpoint();
        }

        /// <summary>The IDs a filter returns, which must not depend on how the query reads whole documents.</summary>
        private static int[] Find(LiteDatabase db, BsonExpression filter)
        {
            var documents = db.GetCollection("records");
            var records = db.GetGeneratedCollection<ReadRecord>("records");
            var ids = documents.Find(filter).Select(d => d["_id"].AsInt32).ToArray();
            documents.Query().Where(filter).ForUpdate().ToEnumerable().Select(d => d["_id"].AsInt32).Should().Equal(ids);
            records.Find(filter).Select(r => r.Id).Should().Equal(ids);
            records.Query().Where(filter).ForUpdate().ToEnumerable().Select(r => r.Id).Should().Equal(ids);
            return ids;
        }

        // Rows 5 and 60: a query for whole documents reads the first 32 rows twice and then, if all matched, once.
        [Theory]
        [InlineData(5, 7L, 0L)]
        [InlineData(60, 7L, 0L)]
        [InlineData(5, 0L, 7L)]
        [InlineData(60, 0L, 7L)]
        public void Last_value_of_a_repeated_field_counts(int row, long first, long last)
        {
            using var file = new TempFile();
            Create(file, (id, document) =>
            {
                document["Score"] = id == row ? first : 9L;
                document["Any"] = new BsonDocument { ["Inner"] = id == row ? first : 9L };
                if (id != row) return;
                document["Scor#"] = last;
                document["An#"] = new BsonDocument { ["Inner"] = 5L, ["Inne#"] = last };
            });
            foreach (var name in new[] { "Score", "Any", "Inner" })
                Patch(file.Filename, Encoding.ASCII.GetBytes(name.Substring(0, name.Length - 1) + "#\0"), Encoding.ASCII.GetBytes(name + "\0"));

            using var db = Open(file);
            var documents = db.GetCollection("records");
            documents.FindById(row)["Score"].AsInt64.Should().Be(last);
            documents.FindById(row)["Any"]["Inner"].AsInt64.Should().Be(last);
            foreach (var field in new[] { "Score", "Any.Inner" })
            {
                Find(db, field + " > 0").Should().Equal(Enumerable.Range(1, 90).Where(id => id != row || last > 0), field);
                documents.Query().OrderBy(field).Limit(1).ToEnumerable().Single()["_id"].AsInt32.Should().Be(row);

                // A query that needs only some fields takes the first value from the document, as LiteDB 5 does.
                documents.Count(field + " > 0").Should().Be(first > 0 ? 90 : 89);
            }
        }

        [Theory]
        [InlineData(5, MaxDate + 1)]
        [InlineData(60, MaxDate + 1)]
        [InlineData(5, long.MaxValue)]
        [InlineData(5, MinDate - 1)]
        [InlineData(60, MinDate - 1)]
        [InlineData(60, long.MinValue)]
        public void Date_beyond_the_range_is_the_nearest_valid_one(int row, long milliseconds)
        {
            using var file = new TempFile();
            Create(file, (id, document) => { if (id == row) document["When"] = _marker; });
            Patch(file.Filename, BitConverter.GetBytes((long)(_marker - BsonValue.UnixEpoch).TotalMilliseconds), BitConverter.GetBytes(milliseconds));

            using var db = Open(file);
            var high = milliseconds > 0;
            var documents = db.GetCollection("records");
            Find(db, BsonExpression.Create("When > @0", new DateTime(1990, 1, 1))).Should().Equal(Enumerable.Range(1, 90).Where(id => id != row || high));
            Find(db, BsonExpression.Create("When < @0", new DateTime(2090, 1, 1))).Should().Equal(Enumerable.Range(1, 90).Where(id => id != row || !high));
            documents.Count(BsonExpression.Create("When > @0", new DateTime(1990, 1, 1))).Should().Be(high ? 90 : 89);
            documents.Query().OrderBy("When", high ? -1 : 1).Limit(1).ToEnumerable().Single()["_id"].AsInt32.Should().Be(row);

            // The recipe of docs/recovering-unreadable-dates.md
            var records = db.GetGeneratedCollection<ReadRecord>("records");
            DateTime min = DateTime.MinValue, max = DateTime.MaxValue;
            var damaged = records.Find(x => x.When == min || x.When == max).ToList();
            damaged.Select(record => record.Id).Should().Equal(row);
            damaged[0].When = _marker;
            records.Update(damaged[0]).Should().BeTrue();
            documents.FindById(row)["When"].AsDateTime.ToUniversalTime().Should().Be(_marker);
        }
    }
}
