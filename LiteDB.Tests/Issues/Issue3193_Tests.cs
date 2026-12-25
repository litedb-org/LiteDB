using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Issues
{
    /// <summary>
    /// A vector has a two-byte length on disk. A document with a longer vector is an ordinary invalid
    /// document: it is refused before anything is written, and the open database stays usable.
    /// </summary>
    public class Issue3193_Tests
    {
        private const int Limit = ushort.MaxValue;

        public enum Place { Field, Array, Document, Deep }

        public enum Write
        {
            Insert, InsertMany, InsertBulk, Update, UpdateMany, UpsertNew, UpsertExisting, SqlUpdate, SelectInto
        }

        public enum Store { Direct, Shared, Encrypted }

        public static IEnumerable<object[]> Writes() =>
            from write in Enum.GetValues(typeof(Write)).Cast<Write>()
            from place in Enum.GetValues(typeof(Place)).Cast<Place>()
            select new object[] { write, place };

        public static IEnumerable<object[]> Stores() =>
            from store in Enum.GetValues(typeof(Store)).Cast<Store>()
            from compact in new[] { CompactStorageMode.Legacy, CompactStorageMode.Compact }
            from transaction in new[] { false, true }
            select new object[] { store, compact, transaction };

        [Theory]
        [MemberData(nameof(Writes))]
        public void Refused_vector_changes_nothing_and_leaves_the_database_usable(Write write, Place place)
        {
            using var db = new LiteDatabase(":memory:");
            var rows = Fill(db);
            var before = Dump(db);

            ShouldRefuse(() => Execute(db, write, Vector(place, Limit + 1)));

            Dump(db).Should().Equal(before);
            Execute(db, write, Vector(place, 3));
            rows.Insert(new BsonDocument { ["_id"] = 50 });
            rows.Exists("_id = 50").Should().BeTrue();
        }

        // The writers refuse such a vector too, but only after the size check. A document that is also too
        // large therefore shows which one came first: the check that runs before the engine changes anything.
        [Theory]
        [MemberData(nameof(Writes))]
        public void Vector_is_refused_before_the_document_is_encoded(Write write, Place place)
        {
            using var db = new LiteDatabase(":memory:");
            Fill(db);

            ShouldRefuse(() => Execute(db, write, Vector(place, 5_000_000)), 5_000_000);
        }

        [Theory]
        [MemberData(nameof(Writes))]
        public void Longest_vector_is_stored_and_read_back(Write write, Place place)
        {
            using var file = new TempFile();
            var value = Vector(place, Limit);

            using (var db = new LiteDatabase(file.Filename))
            {
                Fill(db);
                Execute(db, write, value);
            }

            using (var db = new LiteDatabase(file.Filename))
            {
                var stored = db.GetCollectionNames().SelectMany(x => db.GetCollection(x).FindAll()).Where(x => x.ContainsKey("v")).ToList();
                stored.Should().NotBeEmpty();
                stored.Should().OnlyContain(x => x["v"] == value);
            }
        }

        [Theory]
        [MemberData(nameof(Stores))]
        public void File_keeps_committed_data_and_is_not_marked_as_damaged(Store store, CompactStorageMode compact, bool transaction)
        {
            using var file = new TempFile();
            var connection = new ConnectionString
            {
                Filename = file.Filename,
                Connection = store == Store.Shared ? ConnectionType.Shared : ConnectionType.Direct,
                Password = store == Store.Encrypted ? "secret" : null,
                CompactStorage = compact
            };
            List<string> expected;

            using (var db = new LiteDatabase(connection))
            {
                var rows = Fill(db);
                rows.Insert(Enumerable.Range(100, 50).Select(i => Repeated(i, 3)));
                rows.Insert(Repeated(200, Limit));
                if (transaction) db.BeginTrans();
                ShouldRefuse(() => rows.Insert(Repeated(9, Limit + 1)));
                if (transaction) db.Rollback();

                rows.Insert(Repeated(10, 3));
                expected = Dump(db);
                expected.Should().HaveCount(55);
            }

            if (store != Store.Encrypted)
            {
                var header = File.ReadAllBytes(file.Filename);
                header[HeaderPage.P_INVALID_DATAFILE_STATE].Should().Be(0);
                (header[HeaderPage.P_FILE_VERSION] >= HeaderPage.COMPACT_FILE_VERSION).Should().Be(compact == CompactStorageMode.Compact);
            }

            using (var engine = new LiteEngine(new EngineSettings { Filename = file.Filename, Password = connection.Password }))
            {
                engine.InvalidDatafileState.Should().BeFalse();
            }

            using (var db = new LiteDatabase(connection))
            {
                Dump(db).Should().Equal(expected);
                db.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 11 });
            }
        }

        // The oracle is a document that was always refused as ordinary invalid input: _id null.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Open_transaction_behaves_as_after_any_other_invalid_document(bool commit)
        {
            Script(new BsonDocument { ["_id"] = 9, ["v"] = Vector(Place.Array, Limit + 1) })
                .Should().Equal(Script(new BsonDocument { ["_id"] = BsonValue.Null }));

            List<string> Script(BsonDocument invalid)
            {
                using var db = new LiteDatabase(":memory:");
                var rows = Fill(db);
                var log = new List<string>();

                Log(() => db.BeginTrans());
                Log(() => rows.Insert(new BsonDocument { ["_id"] = 7 }));
                try { rows.Insert(invalid); log.Add("accepted"); }
                catch (LiteException) { log.Add("refused"); }
                Log(() => rows.Insert(new BsonDocument { ["_id"] = 8 }));
                Log(() => commit ? db.Commit() : db.Rollback());
                Log(() => rows.Insert(new BsonDocument { ["_id"] = 10 }));
                log.AddRange(Dump(db));
                return log;

                void Log(Func<object> step)
                {
                    try { log.Add(step().ToString()); }
                    catch (LiteException ex) { log.Add(ex.ErrorCode + " " + ex.Message); }
                }
            }
        }

        [Fact]
        public void Refused_document_in_a_batch_undoes_the_whole_batch()
        {
            using var db = new LiteDatabase(":memory:");
            var rows = Fill(db);
            var before = Dump(db);

            ShouldRefuse(() => rows.Insert(new[]
            {
                new BsonDocument { ["_id"] = 20 },
                new BsonDocument { ["_id"] = 21, ["v"] = Vector(Place.Field, Limit + 1) },
                new BsonDocument { ["_id"] = 22 }
            }));

            Dump(db).Should().Equal(before);
        }

        [Fact]
        public void Refused_document_keeps_its_missing_id_and_creates_no_collection()
        {
            using var db = new LiteDatabase(":memory:");
            var document = new BsonDocument { ["v"] = Vector(Place.Field, Limit + 1) };

            ShouldRefuse(() => db.GetCollection("fresh", BsonAutoId.Int32).Insert(document));

            document.ContainsKey("_id").Should().BeFalse();
            db.GetCollectionNames().Should().BeEmpty();
            db.GetCollection("fresh", BsonAutoId.Int32).Insert(new BsonDocument()).AsInt32.Should().Be(1);
        }

        // The first compact document raises the file version for good, which older versions cannot open.
        [Fact]
        public void Refused_vector_does_not_raise_the_file_version()
        {
            using var file = new TempFile();

            var before = Version(CompactStorageMode.Legacy, rows => rows.Insert(new BsonDocument()));
            Version(CompactStorageMode.Compact, rows => InsertAll(rows, Limit + 1)).Should().Be(before);
            Version(CompactStorageMode.Compact, rows => InsertAll(rows, 3)).Should().BeGreaterThan(before);

            void InsertAll(ILiteCollection<BsonDocument> rows, int length)
            {
                for (var i = 100; i < 150; i++)
                {
                    var document = Repeated(i, length);
                    if (length > Limit) ShouldRefuse(() => rows.Insert(document));
                    else rows.Insert(document);
                }
            }

            byte Version(CompactStorageMode mode, Action<ILiteCollection<BsonDocument>> action)
            {
                using (var db = new LiteDatabase(new ConnectionString { Filename = file.Filename, CompactStorage = mode }))
                {
                    action(db.GetCollection("plain"));
                }
                return File.ReadAllBytes(file.Filename)[HeaderPage.P_FILE_VERSION];
            }
        }

        [Fact]
        public void Document_writers_report_an_invalid_argument_and_not_a_damaged_file()
        {
            var document = new BsonDocument { ["v"] = Vector(Place.Array, Limit + 1) };

            ShouldRefuse(() => BsonSerializer.Serialize(document));
            ShouldRefuse(() =>
            {
                using var writer = new CompactDocumentWriter(new SchemaCatalog());
                writer.Encode(document);
            });
        }

        // Values shared by reference count many times: the size wrapped around the integer range.
        [Theory]
        [InlineData(CompactStorageMode.Legacy, 8_193, false)]
        [InlineData(CompactStorageMode.Legacy, 8_193, true)]
        [InlineData(CompactStorageMode.Legacy, 16_384, false)]
        [InlineData(CompactStorageMode.Legacy, 16_384, true)]
        [InlineData(CompactStorageMode.Compact, 8_193, false)]
        [InlineData(CompactStorageMode.Compact, 16_384, true)]
        public void Document_of_more_than_2_GB_is_refused_as_too_large(CompactStorageMode compact, int count, bool fields)
        {
            using var file = new TempFile();
            using var db = new LiteDatabase(new ConnectionString { Filename = file.Filename, CompactStorage = compact });
            var rows = Fill(db);
            var before = Dump(db);
            var document = new BsonDocument { ["_id"] = 9, ["v"] = Huge(count, fields) };

            Action insert = () => rows.Insert(document);

            insert.Should().Throw<LiteException>().WithMessage("Document size exceed*");
            foreach (var serialize in new Action[]
            {
                () => BsonSerializer.Serialize(document),
#if NET8_0_OR_GREATER
                () => BsonSerializer.Serialize(document, new byte[100].AsMemory()),
                () => BsonSerializer.Serialize(document, new System.Buffers.ArrayBufferWriter<byte>())
#endif
            })
            {
                serialize.Should().Throw<LiteException>().WithMessage("Document size exceed*");
            }
            Dump(db).Should().Equal(before);
            rows.Insert(new BsonDocument { ["_id"] = 10 });
        }

        // A thread with little stack counts the size without recursion.
        [Theory]
        [InlineData(8_193, false)]
        [InlineData(8_193, true)]
        [InlineData(16_384, false)]
        [InlineData(16_384, true)]
        public void Small_stack_refuses_a_document_of_more_than_2_GB_too(int count, bool fields)
        {
            using var db = new LiteDatabase(":memory:");
            var rows = Fill(db);
            var document = new BsonDocument { ["_id"] = 9, ["v"] = Huge(count, fields) };
            Exception error = null;

            BsonValue.CountDeepContainer(document).Should().Be(BsonValue.MAX_BYTES_COUNT);
            var thread = new System.Threading.Thread(() => error = Record.Exception(() => rows.Insert(document)), 128 * 1024);
            thread.Start();
            thread.Join();

            error.Should().BeOfType<LiteException>().Which.Message.Should().StartWith("Document size exceed");
            rows.Insert(new BsonDocument { ["_id"] = 10 });
            rows.Count().Should().Be(4);
        }

        [Theory]
        [InlineData(ConnectionType.Direct)]
        [InlineData(ConnectionType.Shared)]
        public void Query_can_return_but_not_sort_or_index_a_value_of_more_than_2_GB(ConnectionType connection)
        {
            const int count = 8_193;
            using var file = new TempFile();
            using var db = new LiteDatabase(new ConnectionString { Filename = file.Filename, Connection = connection });
            var rows = Fill(db);
            var parameter = new BsonDocument { ["value"] = Huge(count, false) };

            using (var reader = db.Execute("SELECT { _id, v: @value } FROM rows", parameter))
            {
                reader.ToEnumerable().Select(x => x["v"].AsArray.Count).Should().Equal(count, count, count);
            }

            // Shared mode adds up the sizes of the rows it buffers: a huge one after a row of a few KB is still returned.
            parameter["small"] = new string('x', 5_000);
            using (var reader = db.Execute("SELECT { _id, v: IIF(_id = 1, @small, @value) } FROM rows", parameter))
            {
                reader.ToEnumerable().Select(x => x["v"].IsArray).Should().Equal(false, true, true);
            }

            foreach (var sql in new[] { "SELECT $ FROM rows ORDER BY @value", "SELECT $ FROM rows ORDER BY @value LIMIT 2" })
            {
                Action sort = () => { using var reader = db.Execute(sql, parameter); while (reader.Read()) { } };
                sort.Should().Throw<LiteException>().Which.ErrorCode.Should().Be(LiteException.INVALID_INDEX_KEY);
            }

            rows.EnsureIndex("copies", "ARRAY(MAP($.items[*] => $.v))");
            Action index = () => rows.Insert(new BsonDocument
            {
                ["_id"] = 9,
                ["v"] = Vector(Place.Field, Limit),
                ["items"] = new BsonArray(Enumerable.Range(0, count).Select(i => new BsonValue(i)))
            });
            index.Should().Throw<LiteException>().Which.ErrorCode.Should().Be(LiteException.INVALID_INDEX_KEY);
            rows.Insert(new BsonDocument { ["_id"] = 10 });
            rows.Count().Should().Be(4);
        }

        [Fact]
        public void Long_name_of_a_value_of_more_than_2_GB_does_not_overflow_the_size()
        {
            var document = new BsonDocument { [new string('n', 2_000)] = Huge(16_384, false) };

            Action serialize = () => BsonSerializer.Serialize(document);

            serialize.Should().Throw<LiteException>().WithMessage("Document size exceed*");
        }

        [Fact]
        public void Serializer_accepts_more_than_an_engine_stores()
        {
            var document = new BsonDocument { ["b"] = new byte[20_000_000] };

            BsonSerializer.Serialize(document).Length.Should().BeGreaterThan(Constants.MAX_DOCUMENT_SIZE);
        }

        // The file record is written after the content. It was refused only then, with the old content gone.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Refused_file_record_keeps_the_stored_file(bool vector)
        {
            using var db = new LiteDatabase(new MemoryStream());
            var content = Enumerable.Range(0, 600_000).Select(x => (byte)x).ToArray();
            db.FileStorage.Upload("file", "old.bin", new MemoryStream(content));
            var metadata = new BsonDocument { ["v"] = vector ? Vector(Place.Array, Limit + 1) : new byte[Constants.MAX_DOCUMENT_SIZE - 50] };

            foreach (var write in new Action[]
            {
                () => db.FileStorage.OpenWrite("file", "new.bin", metadata),
                () => db.FileStorage.Upload("file", "new.bin", new MemoryStream(new byte[10]), metadata),
                () => db.FileStorage.SetMetadata("file", metadata)
            })
            {
                write.Should().Throw<LiteException>().WithMessage(vector ? "Vector has*" : "Document size exceed*");
            }

            var read = new MemoryStream();
            db.FileStorage.Download("file", read).Filename.Should().Be("old.bin");
            read.ToArray().Should().Equal(content);

            metadata["v"] = new byte[Constants.MAX_DOCUMENT_SIZE - 300];
            using (var stream = db.FileStorage.OpenWrite("file", "new.bin", metadata)) stream.WriteByte(7);
            db.FileStorage.FindById("file").Metadata["v"].AsBinary.Length.Should().Be(Constants.MAX_DOCUMENT_SIZE - 300);
        }

        // The record is what the mapper of the database makes of the file.
        [Fact]
        public void File_record_is_checked_as_the_mapper_stores_it()
        {
            var mapper = new BsonMapper();
            mapper.Entity<LiteFileInfo<string>>().Ignore(x => x.Metadata);
            using var db = new LiteDatabase(new MemoryStream(), mapper);

            db.FileStorage.Upload("file", "a.bin", new MemoryStream(new byte[] { 1 }), new BsonDocument { ["b"] = new byte[20_000_000] });

            db.FileStorage.Exists("file").Should().BeTrue();
        }

        // Holds one vector many times by reference, so it needs little memory.
        private static BsonValue Huge(int count, bool fields)
        {
            var vector = Vector(Place.Field, Limit);
            if (!fields) return new BsonArray(Enumerable.Repeat(vector, count));

            return new BsonDocument(Enumerable.Range(0, count).ToDictionary(i => "f" + i, i => vector));
        }

        // Compact storage starts once documents repeat their field names.
        private static BsonDocument Repeated(int id, int length)
        {
            var document = new BsonDocument { ["_id"] = id, ["v"] = Vector(Place.Array, length) };
            for (var field = 0; field < 15; field++) document["RepeatedPropertyName" + field] = id;
            return document;
        }

        private static void ShouldRefuse(Action write, int length = Limit + 1)
        {
            var error = write.Should().Throw<LiteException>().Which;
            error.ErrorCode.Should().Be(LiteException.INVALID_DATA_TYPE);
            error.Message.Should().Contain(length.ToString()).And.Contain("65535");
        }

        private static ILiteCollection<BsonDocument> Fill(LiteDatabase db)
        {
            var rows = db.GetCollection("rows");
            rows.EnsureIndex("name");
            rows.Insert(Enumerable.Range(1, 3).Select(i => new BsonDocument { ["_id"] = i, ["name"] = "n" + i, ["pad"] = new string('x', 100) }));
            return rows;
        }

        private static List<string> Dump(LiteDatabase db) =>
            db.GetCollectionNames().OrderBy(x => x, StringComparer.Ordinal)
                .SelectMany(name => db.GetCollection(name).FindAll().Select(x => name + " " + JsonSerializer.Serialize(x))).ToList();

        private static BsonValue Vector(Place place, int length)
        {
            var vector = new BsonVector(Enumerable.Range(0, length).Select(i => (float)i).ToArray());
            switch (place)
            {
                case Place.Field: return vector;
                case Place.Array: return new BsonArray { 1, vector };
                case Place.Document: return new BsonDocument { ["inner"] = vector };
                default: return new BsonDocument { ["list"] = new BsonArray { new BsonDocument { ["inner"] = new BsonArray { vector } } } };
            }
        }

        private static void Execute(LiteDatabase db, Write write, BsonValue value)
        {
            var rows = db.GetCollection("rows");
            var parameter = new BsonDocument { ["value"] = value };

            switch (write)
            {
                case Write.Insert: rows.Insert(Document(9)); break;
                case Write.InsertMany: rows.Insert(new[] { new BsonDocument { ["_id"] = 8 }, Document(9) }); break;
                case Write.InsertBulk: rows.InsertBulk(new[] { new BsonDocument { ["_id"] = 8 }, Document(9) }); break;
                case Write.Update: rows.Update(Document(2)).Should().BeTrue(); break;
                case Write.UpdateMany: rows.UpdateMany(BsonExpression.Create("{ v: @value }", parameter), "_id = 2").Should().Be(1); break;
                case Write.UpsertNew: rows.Upsert(Document(9)).Should().BeTrue(); break;
                case Write.UpsertExisting: rows.Upsert(Document(2)).Should().BeFalse(); break;
                case Write.SqlUpdate: Run("UPDATE rows SET v = @value WHERE _id = 2"); break;
                case Write.SelectInto: Run("SELECT { _id: $._id, v: @value } INTO copy FROM rows"); break;
            }

            BsonDocument Document(int id) => new BsonDocument { ["_id"] = id, ["name"] = "new", ["v"] = value };

            void Run(string sql)
            {
                using var reader = db.Execute(sql, parameter);
                while (reader.Read()) { }
            }
        }
    }
}
