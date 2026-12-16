using System;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Engine
{
    public class CompactStorageAdmission_Tests
    {
        [Fact]
        public void Unproductive_compact_sampling_backs_off_exponentially_and_a_useful_row_restores_it()
        {
            var sampling = new CompactSampling();
            int Skipped(ref CompactSampling state)
            {
                var count = 0;
                while (state.Skip()) count++;
                return count;
            }
            void Miss(ref CompactSampling state, int count)
            {
                for (var i = 0; i < count; i++)
                {
                    state.Skip().Should().BeFalse("every row between skips is sampled");
                    state.Observe(false);
                }
            }
            Miss(ref sampling, CompactSampling.Misses - 1);
            Skipped(ref sampling).Should().Be(0, "fewer misses than a run never skip");
            Miss(ref sampling, 1);
            var expected = CompactSampling.FirstSkip;
            for (var run = 0; run < 8; run++)
            {
                Skipped(ref sampling).Should().Be(expected);
                Miss(ref sampling, CompactSampling.Misses);
                expected = Math.Min(expected * 2, CompactSampling.MaxSkip);
            }
            expected.Should().Be(CompactSampling.MaxSkip);
            Skipped(ref sampling).Should().Be(CompactSampling.MaxSkip);
            sampling.Observe(true);
            Miss(ref sampling, CompactSampling.Misses);
            Skipped(ref sampling).Should().Be(CompactSampling.FirstSkip, "a useful row restores the first skip");
        }

        [Fact]
        public void Scalar_rows_that_compact_after_a_long_unproductive_run_are_still_admitted_and_read_back()
        {
            using var stream = new MemoryStream();
            using var db = new LiteDatabase(new LiteEngine(new EngineSettings { DataStream = stream, CompactStorage = CompactStorageMode.Compact }));
            var col = db.GetCollection("docs");
            // One-off field names never compact; then a repeated wide shape does.
            var unique = Enumerable.Range(1, 3000).Select(id =>
            {
                var doc = new BsonDocument { ["_id"] = id };
                for (var f = 0; f < 6; f++) doc[$"Unique_{id}_{f}"] = id;
                return doc;
            });
            var shaped = Enumerable.Range(3001, 6000).Select(id =>
            {
                var doc = new BsonDocument { ["_id"] = id };
                for (var f = 0; f < 12; f++) doc[$"a_rather_long_repeated_field_name_{f}"] = id + f;
                return doc;
            });
            db.BeginTrans().Should().BeTrue();
            col.Insert(unique.Concat(shaped)).Should().Be(9000);
            db.Commit().Should().BeTrue();
            db.Checkpoint();
            stream.ToArray()[HeaderPage.P_FILE_VERSION].Should().NotBe(HeaderPage.INDEX_FILE_VERSION,
                "sampling resumes within the capped skip and admits the shaped rows to compact storage");
            col.Count().Should().Be(9000);
            col.FindById(1)["Unique_1_5"].AsInt32.Should().Be(1);
            col.FindById(9000)["a_rather_long_repeated_field_name_11"].AsInt32.Should().Be(9011);
            col.FindAll().Select(doc => doc["_id"].AsInt32).Should().BeEquivalentTo(Enumerable.Range(1, 9000));
        }

        [Fact]
        public void Updating_one_off_shapes_does_not_create_catalogs()
        {
            using var stream = new MemoryStream();
            using var db = new LiteDatabase(new LiteEngine(new EngineSettings { DataStream = stream, CompactStorage = CompactStorageMode.Compact }));
            var docs = Enumerable.Range(1, 1000).Select(id =>
            {
                var doc = new BsonDocument { ["_id"] = id };
                for (var f = 0; f < 15; f++) doc[$"Unique_{id}_{f}"] = id;
                return doc;
            }).ToArray();
            db.GetCollection("docs").Insert(docs);
            db.GetCollection("docs").Update(docs);
            db.Checkpoint();
            stream.ToArray()[59].Should().Be(HeaderPage.INDEX_FILE_VERSION);
            db.GetCollection("docs").FindAll().Count().Should().Be(1000);
        }

        [Fact]
        public void Oversized_logical_bson_remains_invalid_even_with_compact_enabled()
        {
            using var stream = new MemoryStream();
            using var db = new LiteDatabase(new LiteEngine(new EngineSettings { DataStream = stream, CompactStorage = CompactStorageMode.Compact }));
            Action insert = () => db.GetCollection("docs").Insert(new BsonDocument
            {
                ["_id"] = 1, ["payload"] = new byte[Constants.MAX_DOCUMENT_SIZE]
            });
            insert.Should().Throw<LiteException>().WithMessage("Document size exceed*");
            stream.ToArray()[59].Should().Be(HeaderPage.INDEX_FILE_VERSION);
        }

        [Fact]
        public void Malformed_unicode_is_rejected_just_as_in_public_bson()
        {
            using var db = new LiteDatabase(new ConnectionString { Filename = ":memory:", CompactStorage = CompactStorageMode.Compact });
            var doc = CompactStorage_Tests.Document(1);
            doc["Text"] = "unpaired\ud800";
            Action serialize = () => BsonSerializer.Serialize(doc);
            Action insert = () => db.GetCollection("docs").Insert(doc);
            serialize.Should().Throw<System.Text.EncoderFallbackException>();
            insert.Should().Throw<System.Text.EncoderFallbackException>();
        }
    }
}
