using System.Collections.Generic;
using System.IO;
using System.Linq;
using FluentAssertions;
using Xunit;

namespace LiteDB.Tests.Document
{
    /// <summary>
    /// docs/migration-v6.md, "Large ulong keys in raw documents": LiteDB 5.0.21 stored a ulong that was assigned to
    /// a BsonValue as the nearest Double, v6 stores and searches the exact Int64. The section's advice and its
    /// loop run here on documents with the keys 5.0.21 wrote.
    /// </summary>
    public class UnsignedKeyMigration_Tests
    {
        private const ulong Rounded = 175928847299117063UL; // above 2^53, not a Double
        private const ulong Exact = 1UL << 60;              // above 2^53, but a Double
        private const ulong Small = 12345UL;
        private const ulong Discord = 1129384756473829101UL;

        [Fact]
        public void Only_keys_that_are_no_double_are_missed_and_the_old_spelling_still_finds_them()
        {
            using var db = new LiteDatabase(new MemoryStream());
            var col = Written_by_5_0_21(db);
            col.FindById(Small)["n"].AsInt32.Should().Be(3);
            col.FindById(Exact)["n"].AsInt32.Should().Be(2);
            Assert.Null(col.FindById(Rounded));
            Assert.Null(col.FindById(Discord));
            col.Update(new BsonDocument { ["_id"] = Rounded }).Should().BeFalse();

            foreach (var id in new[] { Rounded, Exact, Small, Discord }) Assert.NotNull(col.FindById((double)id));
            col.Count(Query.EQ("user", (double)Rounded)).Should().Be(1);
            col.Count(Query.EQ("user", Rounded)).Should().Be(0);
        }

        [Fact]
        public void The_loop_of_the_guide_gives_every_known_id_its_exact_key()
        {
            using var db = new LiteDatabase(new MemoryStream());
            var col = Written_by_5_0_21(db);
            var knownIds = new[] { Rounded, Exact, Small, Discord, 9007199254740995UL };

            for (var run = 0; run < 2; run++) // a second run changes nothing
            {
                Rewrite(db, col, knownIds).Should().BeEmpty();
                col.Count().Should().Be(4);
                foreach (var (id, n) in new[] { (Rounded, 1), (Exact, 2), (Small, 3), (Discord, 4) })
                {
                    var doc = col.FindById(id);
                    doc["n"].AsInt32.Should().Be(n);
                    doc["_id"].IsInt64.Should().BeTrue();
                    doc["_id"].AsInt64.Should().Be((long)id);
                    col.Upsert(doc).Should().BeFalse("the document is found, so it is updated");
                }
            }
        }

        [Fact]
        public void The_loop_reports_an_id_that_v6_has_written_a_second_document_for()
        {
            using var db = new LiteDatabase(new MemoryStream());
            var col = Written_by_5_0_21(db);
            col.Upsert(new BsonDocument { ["_id"] = Rounded, ["n"] = 100 }).Should().BeTrue("the old document is not found");

            Rewrite(db, col, new[] { Rounded, Small }).Should().Equal(Rounded);
            col.FindById(Rounded)["n"].AsInt32.Should().Be(100);
            col.FindById((double)Rounded)["n"].AsInt32.Should().Be(1, "neither document is overwritten");
            col.FindById(Small)["_id"].IsInt64.Should().BeTrue();
        }

        /// <summary>The loop of the guide, unchanged.</summary>
        private static List<ulong> Rewrite(LiteDatabase db, ILiteCollection<BsonDocument> col, IEnumerable<ulong> knownIds)
        {
            var twice = new List<ulong>();
            db.BeginTrans();
            foreach (ulong id in knownIds)
            {
                var old = col.FindById((double)id);                 // the key as 5.0.21 stored it
                if (old == null || !old["_id"].IsDouble) continue;  // not there, or already rewritten
                var now = col.FindById(id);
                if (now != null && !now["_id"].IsDouble) { twice.Add(id); continue; } // v6 has added one: compare the two
                col.Delete(old["_id"]);
                old["_id"] = id;
                col.Insert(old);
            }
            db.Commit();
            return twice;
        }

        private static ILiteCollection<BsonDocument> Written_by_5_0_21(LiteDatabase db)
        {
            var col = db.GetCollection("raw");
            col.Insert(new[] { Rounded, Exact, Small, Discord }.Select((id, i) => new BsonDocument
            {
                ["_id"] = (double)id, ["user"] = (double)id, ["n"] = i + 1 // what 5.0.21 made of ["_id"] = id
            }));
            col.EnsureIndex("user");
            return col;
        }
    }
}
