using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Mapper
{
    /// <summary>
    /// Constructors and property setters of an entity are user code. They run after the engine has finished reading
    /// the document, so they can throw anything, use the database, and see their calls in declaration order.
    /// </summary>
    public class GeneratedReadUserCode_Tests : IDisposable
    {
        public void Dispose() => ReadRecord.OnSet = null;

        private static ILiteCollection<ReadRecord> Fill(LiteDatabase db, int rows = 20)
        {
            var records = db.GetGeneratedCollection<ReadRecord>("records");
            records.Insert(Enumerable.Range(1, rows).Select(ReadRecord.Create));
            return records;
        }

        public static IEnumerable<object[]> Failures() =>
            from mode in new[] { CompactStorageMode.Legacy, CompactStorageMode.Compact }
            from direct in new[] { true, false }
            from error in new Exception[]
            {
                new IOException("disk of the user"), new InvalidOperationException("state of the user"), new ArgumentException("argument of the user"),
                new LiteException(LiteException.INVALID_DATAFILE_STATE, "looks like damage"), new NullReferenceException("null of the user")
            }
            select new object[] { mode, direct, error.GetType().Name, error };

        // The document path runs the same assertions: it is the behavior to keep.
        [Theory]
        [MemberData(nameof(Failures), DisableDiscoveryEnumeration = true)]
        public void Exception_of_a_setter_reaches_the_caller_unchanged_and_the_database_stays_usable(
            CompactStorageMode mode, bool direct, string name, Exception error)
        {
            using var file = new TempFile();
            using var db = GeneratedRead_Tests.Open(mode, direct, file.Filename);
            var records = Fill(db);
            void Fail(ReadRecord entity, string property)
            {
                if (property == nameof(ReadRecord.Score) && entity.Id == 5) throw error;
            }
            Exception Caught(Action action)
            {
                ReadRecord.OnSet = Fail;
                try { action(); }
                catch (Exception ex) { return ex; }
                finally { ReadRecord.OnSet = null; }
                return null;
            }

            Caught(() => records.FindById(5)).Should().BeSameAs(error, name);
            Caught(() => records.FindAll().ToList()).Should().BeSameAs(error);
            Caught(() => records.Query().OrderBy("Name").ToList()).Should().BeSameAs(error);
            Caught(() => records.FindOne("_id = 5")).Should().BeSameAs(error);

            // The enumeration goes on with the next entity after the failure.
            using (var rows = records.FindAll().GetEnumerator())
            {
                for (var id = 1; id < 5; id++) rows.MoveNext().Should().BeTrue();
                Caught(() => rows.MoveNext()).Should().BeSameAs(error);
                rows.MoveNext().Should().BeTrue();
                rows.Current.Id.Should().Be(6);
            }

            records.FindById(5).Describe().Should().Be(records.FindAll().Single(r => r.Id == 5).Describe());
            records.Insert(ReadRecord.Create(100));
            records.Count().Should().Be(21);
            db.Checkpoint();
        }

        [Theory]
        [InlineData(CompactStorageMode.Legacy)]
        [InlineData(CompactStorageMode.Compact)]
        public void Damaged_text_is_found_before_any_user_code_runs(CompactStorageMode mode)
        {
            using var file = new TempFile();
            using (var db = GeneratedRead_Tests.Open(mode, true, file.Filename))
            {
                var records = db.GetGeneratedCollection<ReadRecord>("records");
                for (var id = 1; id <= 20; id++)
                {
                    var record = ReadRecord.Create(id);
                    if (id == 7) record.Tags = new List<string> { "TextToDamage" };
                    records.Insert(record);
                }
                GeneratedRead_Tests.CompactStorage(db).Should().Be(mode == CompactStorageMode.Compact);
                db.Checkpoint();
            }
            var bytes = File.ReadAllBytes(file.Filename);
            var text = System.Text.Encoding.ASCII.GetBytes("TextToDamage");
            var positions = Enumerable.Range(0, bytes.Length - text.Length).Where(i => !text.Where((b, j) => bytes[i + j] != b).Any()).ToArray();
            positions.Should().NotBeEmpty();
            foreach (var position in positions)
            {
                bytes[position + 3] = 0xFF;
                // A page with a valid checksum: only decoding the text can find this.
                PageChecksum.Write(new BufferSlice(bytes, position / Constants.PAGE_SIZE * Constants.PAGE_SIZE, Constants.PAGE_SIZE));
            }
            File.WriteAllBytes(file.Filename, bytes);

            string Failure(bool direct)
            {
                using var db = GeneratedRead_Tests.Open(mode, direct, file.Filename);
                var records = db.GetGeneratedCollection<ReadRecord>("records");
                var created = 0;
                ReadRecord.OnSet = (entity, property) => created++;
                Exception error = null;
                try { records.FindById(7); }
                catch (Exception ex) { error = ex; }
                ReadRecord.OnSet = null;
                created.Should().Be(0, "the document is refused before the entity exists");
                // Damage in a BSON document stops the engine; a compact one is refused by itself.
                if (mode == CompactStorageMode.Compact) records.FindById(8).Id.Should().Be(8);
                else records.Invoking(x => x.FindById(8)).Should().Throw<LiteException>().Which.ErrorCode.Should().Be(LiteException.INVALID_DATAFILE_STATE);
                error.Should().NotBeNull();
                return error.GetType().Name + "/" + (error as LiteException)?.ErrorCode + "/" + error.Message;
            }

            Failure(true).Should().Be(Failure(false));
        }

        [Fact]
        public void Setters_run_in_declaration_order_whatever_the_stored_order()
        {
            using var db = GeneratedRead_Tests.Open(CompactStorageMode.Legacy, true);
            db.GetCollection("records").Insert(new BsonDocument { ["Score"] = 5L, ["Name"] = "stored last", ["_id"] = 1 });
            var calls = new List<string>();
            ReadRecord.OnSet = (entity, property) => calls.Add(entity.Id + property + entity.Name);
            db.GetGeneratedCollection<ReadRecord>("records").FindById(1);
            calls.Should().Equal("1Name", "1Scorestored last");
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void Setter_can_use_the_same_database(bool direct)
        {
            using var db = GeneratedRead_Tests.Open(CompactStorageMode.Compact, direct);
            var records = Fill(db);
            var expected = records.FindAll().Select(r => r.Describe()).ToArray();
            var nested = 0;
            ReadRecord.OnSet = (entity, property) =>
            {
                if (property != nameof(ReadRecord.Name) || nested++ > 200) return;
                var hook = ReadRecord.OnSet;
                ReadRecord.OnSet = null;
                var id = entity.Id % 20 + 1;
                records.FindById(id).Describe().Should().Be(expected[id - 1]);
                records.Find("Score = " + id % 10).Should().NotBeEmpty();
                db.GetCollection("log").Insert(new BsonDocument { ["seen"] = entity.Id });
                ReadRecord.OnSet = hook;
            };

            records.FindAll().Select(r => r.Describe()).ToArray().Should().Equal(expected);
            records.FindById(3).Describe().Should().Be(expected[2]);
            ReadRecord.OnSet = null;
            db.GetCollection("log").FindAll().Select(d => d["seen"].AsInt32).Should().BeEquivalentTo(Enumerable.Range(1, 20).Concat(new[] { 3 }));
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void Setter_can_move_the_query_that_is_creating_the_entity(bool direct)
        {
            using var db = GeneratedRead_Tests.Open(CompactStorageMode.Compact, direct);
            var records = Fill(db);
            var expected = records.FindAll().Select(r => r.Describe()).ToArray();
            using var rows = records.FindAll().GetEnumerator();
            string inner = null;
            ReadRecord.OnSet = (entity, property) =>
            {
                if (entity.Id != 4 || property != nameof(ReadRecord.Name)) return;
                rows.MoveNext().Should().BeTrue();
                inner = rows.Current.Describe();
            };

            for (var i = 0; i < 4; i++) rows.MoveNext().Should().BeTrue();
            rows.Current.Describe().Should().Be(expected[3], "the rest of row 4 must not come from row 5");
            inner.Should().Be(expected[4]);
            rows.MoveNext().Should().BeTrue();
            rows.Current.Describe().Should().Be(expected[5]);
        }

        [Theory]
        [InlineData(CompactStorageMode.Legacy)]
        [InlineData(CompactStorageMode.Compact)]
        public void Early_disposal_and_interleaved_readers_in_one_transaction_keep_their_entities(CompactStorageMode mode)
        {
            using var file = new TempFile();
            using var db = new LiteDatabase(new ConnectionString
            {
                // Every row runs a safepoint that releases pages.
                Filename = file.Filename, CompactStorage = mode, TransactionPageLimit = 1, CacheSize = 65536
            }, ReadRecord.Mapper(true));
            var records = db.GetGeneratedCollection<ReadRecord>("records");
            ReadRecord Large(int id)
            {
                var record = ReadRecord.Create(id);
                record.Codes = new[] { new string((char)('a' + id % 20), 20_000), "é" + id };
                return record;
            }
            records.Insert(Enumerable.Range(1, 40).Select(Large));
            db.Checkpoint();
            var expected = Enumerable.Range(1, 40).Select(id => records.FindById(id).Describe()).ToArray();

            db.BeginTrans().Should().BeTrue();
            records.Update(Large(40)).Should().BeTrue();
            var kept = new List<ReadRecord>();
            using (var first = records.FindAll().GetEnumerator())
            using (var second = records.Query().OrderBy("_id", Query.Descending).ToEnumerable().GetEnumerator())
            {
                for (var i = 0; i < 25; i++)
                {
                    first.MoveNext().Should().BeTrue();
                    second.MoveNext().Should().BeTrue();
                    kept.Add(first.Current);
                    kept.Add(second.Current);
                    if (i == 10) records.FindAll().First().Describe().Should().Be(expected[0], "a third reader is left early");
                }
            }
            records.Update(Large(1)).Should().BeTrue("disposing the readers keeps the transaction");
            db.Rollback().Should().BeTrue();
            for (var i = 0; i < 25; i++)
            {
                kept[2 * i].Describe().Should().Be(expected[i]);
                kept[2 * i + 1].Describe().Should().Be(expected[39 - i]);
            }
        }

        [Fact]
        public void Reader_is_refused_outside_the_read_method()
        {
            GeneratedDocumentReader kept = null;
            var mapper = ReadRecord.Mapper(true, (reader, options) =>
            {
                kept = reader;
                return ReadRecord.Read(reader, options);
            });
            using var db = new LiteDatabase(new MemoryStream(), mapper);
            Fill(db).FindById(1).Id.Should().Be(1);
            kept.Should().NotBeNull();
            kept.Invoking(r => r.ReadInt32(0)).Should().Throw<InvalidOperationException>();
            kept.Invoking(r => r.HasValue(0)).Should().Throw<InvalidOperationException>();
        }

        [Fact]
        public void Map_constructor_refuses_missing_arguments()
        {
            Func<GeneratedDocumentReader, GeneratedExecutionOptions, ReadRecord> read = ReadRecord.Read;
            FluentActions.Invoking(() => new GeneratedEntityMap<ReadRecord>(ReadRecord.Serialize, ReadRecord.Deserialize, null, read)).Should().Throw<ArgumentNullException>();
            FluentActions.Invoking(() => new GeneratedEntityMap<ReadRecord>(ReadRecord.Serialize, ReadRecord.Deserialize, ReadRecord.Fields, null)).Should().Throw<ArgumentNullException>();
            FluentActions.Invoking(() => new GeneratedEntityMap<ReadRecord>(null, ReadRecord.Deserialize, ReadRecord.Fields, read)).Should().Throw<ArgumentNullException>();
            FluentActions.Invoking(() => new GeneratedEntityMap<ReadRecord>(ReadRecord.Serialize, ReadRecord.Deserialize, new[] { "a", "A" }, read)).Should().Throw<ArgumentException>();
        }
    }
}
