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
    /// A document nested deeper than the reader accepts was stored and checkpointed, and every read that reached it
    /// stopped the engine with error 999 (#2981). Writes now refuse it before they change anything.
    /// </summary>
    public class Issue2981_Tests
    {
        private const int Limit = 256;

        private static readonly Dictionary<string, Action<LiteDatabase, BsonDocument>> Writes = new Dictionary<string, Action<LiteDatabase, BsonDocument>>
        {
            ["insert"] = (db, doc) => db.GetCollection("rows").Insert(doc),
            ["insert many"] = (db, doc) => db.GetCollection("rows").Insert(new[] { new BsonDocument { ["_id"] = 50 }, doc }),
            ["insert bulk"] = (db, doc) => db.GetCollection("rows").InsertBulk(new[] { new BsonDocument { ["_id"] = 50 }, doc }),
            ["upsert"] = (db, doc) => db.GetCollection("rows").Upsert(doc),
            ["upsert existing"] = (db, doc) => { doc["_id"] = 1; db.GetCollection("rows").Upsert(doc); },
            ["update"] = (db, doc) => { doc["_id"] = 1; db.GetCollection("rows").Update(doc); },
            ["update many"] = (db, doc) => { doc["_id"] = 2; db.GetCollection("rows").Update(new[] { new BsonDocument { ["_id"] = 1, ["changed"] = true }, doc }); },
            ["sql insert"] = (db, doc) => db.Execute("INSERT INTO rows VALUES " + JsonSerializer.Serialize(doc)).Dispose(),
            ["sql update"] = (db, doc) => db.Execute("UPDATE rows SET { Value: @0 } WHERE _id = 1", doc["Value"]).Dispose(),
            ["sql select into"] = (db, doc) => db.Execute("SELECT { _id: 100, Value: @0 } INTO rows FROM rows WHERE _id = 1", doc["Value"]).Dispose(),
        };

        public static IEnumerable<object[]> WriteCases() =>
            from write in Writes.Keys
            from mode in new[] { "direct", "shared", "encrypted" }
            select new object[] { write, mode };

        [Theory]
        [MemberData(nameof(WriteCases))]
        public void Refused_document_changes_nothing_and_the_engine_goes_on(string write, string mode)
        {
            using var file = new TempFile();
            using (var db = Open(file, mode))
            {
                var rows = db.GetCollection("rows");
                rows.EnsureIndex("name");
                rows.Insert(Enumerable.Range(1, 3).Select(Row));
                db.Checkpoint();

                Action refused = () => Writes[write](db, NestedDocuments.Create(100, Limit + 1));
                refused.Should().Throw<LiteException>().Which.ErrorCode.Should().Be(LiteException.DOCUMENT_MAX_DEPTH);

                Rows(db).Should().Equal(Text(1), Text(2), Text(3));
                rows.Insert(Row(4));
                Rows(db).Should().Equal(Text(1), Text(2), Text(3), Text(4));
            }

            if (mode == "direct") File.ReadAllBytes(file.Filename)[HeaderPage.P_INVALID_DATAFILE_STATE].Should().Be(0);
            using (var db = Open(file, mode))
            {
                Rows(db).Should().Equal(Text(1), Text(2), Text(3), Text(4));
                db.GetCollection("rows").Find(Query.EQ("name", "row4")).Should().ContainSingle();
            }
        }

        // Every operation accepts the deepest supported document, and every way to read it returns it whole.
        [Theory]
        [MemberData(nameof(WriteCases))]
        public void Deepest_supported_document_can_be_read_back(string write, string mode)
        {
            using var file = new TempFile();
            using (var db = Open(file, mode))
            {
                db.GetCollection("rows").Insert(Enumerable.Range(1, 3).Select(Row));
                Writes[write](db, NestedDocuments.Create(100, Limit));
                VerifyDeepest(db);
                db.Checkpoint();
            }

            using (var db = Open(file, mode))
            {
                VerifyDeepest(db);
                db.Rebuild();
                VerifyDeepest(db);
                db.CollectionExists("_rebuild_errors").Should().BeFalse();
            }
        }

        private static void VerifyDeepest(LiteDatabase db)
        {
            var rows = db.GetCollection("rows");
            var scanned = rows.FindAll().Where(x => x.ContainsKey("Value")).ToList();
            scanned.Should().ContainSingle();
            NestedDocuments.Depth(scanned[0]).Should().Be(Limit);
            NestedDocuments.Depth(rows.FindById(scanned[0]["_id"])).Should().Be(Limit);
            db.Execute("SELECT { found: _id } FROM rows WHERE Value.next != null").ToList()
                .Single()["found"].Should().Be(scanned[0]["_id"]);
        }

        [Theory]
        [InlineData(CompactStorageMode.Auto)]
        [InlineData(CompactStorageMode.Legacy)]
        public void Arrays_count_like_documents_in_every_storage_format(CompactStorageMode storage)
        {
            using var file = new TempFile();
            using var db = new LiteDatabase(new ConnectionString { Filename = file.Filename, CompactStorage = storage });
            var rows = db.GetCollection("rows");
            var shapes = new Func<int, bool>[] { _ => false, _ => true, level => level % 2 == 0 };

            for (var i = 0; i < shapes.Length; i++)
            {
                foreach (var containers in new[] { 64, 65, 66, 202, Limit })
                {
                    var id = i * 1000 + containers;
                    rows.Insert(NestedDocuments.Create(id, containers, shapes[i]));
                    NestedDocuments.Depth(rows.FindById(id)).Should().Be(containers);
                }

                Action refused = () => rows.Insert(NestedDocuments.Create(9999, Limit + 1, shapes[i]));
                refused.Should().Throw<LiteException>().Which.ErrorCode.Should().Be(LiteException.DOCUMENT_MAX_DEPTH);
            }

            rows.Count().Should().Be(15);
        }

        // A deep value next to flat ones, not on the last path only.
        [Fact]
        public void Depth_is_checked_on_every_path_of_the_document()
        {
            using var db = new LiteDatabase(new MemoryStream());
            var document = NestedDocuments.Create(1, 3);
            document["list"] = new BsonArray { 1, NestedDocuments.Create(2, Limit)["Value"], "last" };
            document["flat"] = 1;

            Action refused = () => db.GetCollection("rows").Insert(document);
            refused.Should().Throw<LiteException>().Which.ErrorCode.Should().Be(LiteException.DOCUMENT_MAX_DEPTH);
            db.GetCollectionNames().Should().BeEmpty();
        }

        [Fact]
        public void Circular_reference_is_refused_instead_of_ending_the_process()
        {
            using var db = new LiteDatabase(new MemoryStream());
            var rows = db.GetCollection("rows");
            var document = new BsonDocument { ["_id"] = 1 };
            document["self"] = new BsonArray { document };

            foreach (var write in new Action[] { () => rows.Insert(document), () => rows.Upsert(document) })
            {
                write.Should().Throw<LiteException>().Which.ErrorCode.Should().Be(LiteException.DOCUMENT_MAX_DEPTH);
            }

            rows.Insert(Row(1));
            rows.Count().Should().Be(1);
        }

        [Fact]
        public void Refused_document_gets_no_id_and_uses_no_sequence_number()
        {
            using var db = new LiteDatabase(new MemoryStream());
            var rows = db.GetCollection("rows", BsonAutoId.Int32);
            rows.Insert(new BsonDocument()).AsInt32.Should().Be(1);

            var deep = NestedDocuments.Create(0, Limit + 1);
            deep.Remove("_id");
            Action refused = () => rows.Insert(deep);
            refused.Should().Throw<LiteException>();
            deep.ContainsKey("_id").Should().BeFalse();

            var numbered = NestedDocuments.Create(500, Limit + 1);
            refused = () => rows.Insert(numbered);
            refused.Should().Throw<LiteException>();

            rows.Insert(new BsonDocument()).AsInt32.Should().Be(2);
        }

        // The file record is written after the content. Its metadata was refused only then, with the old content gone.
        [Theory]
        [InlineData(false, false)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public void Refused_file_metadata_keeps_the_stored_file(bool replace, bool arrays)
        {
            using var db = new LiteDatabase(new MemoryStream());
            var content = Enumerable.Range(0, 600_000).Select(x => (byte)x).ToArray();
            if (replace) db.FileStorage.Upload("file", "old.bin", new MemoryStream(content));
            var metadata = NestedDocuments.Create(1, Limit, _ => arrays);

            foreach (var write in new Action[]
            {
                () => db.FileStorage.OpenWrite("file", "new.bin", metadata),
                () => db.FileStorage.Upload("file", "new.bin", new MemoryStream(new byte[10]), metadata),
                () => { var file = db.FileStorage.FindById("file") ?? throw LiteException.DocumentNestingLimit(Limit); file.Metadata = metadata; file.OpenWrite(); }
            })
            {
                write.Should().Throw<LiteException>().Which.ErrorCode.Should().Be(LiteException.DOCUMENT_MAX_DEPTH);
            }

            db.GetCollection("_chunks").Count().Should().Be(replace ? 3 : 0);
            if (replace)
            {
                var read = new MemoryStream();
                db.FileStorage.Download("file", read).Filename.Should().Be("old.bin");
                read.ToArray().Should().Equal(content);
            }

            using (var stream = db.FileStorage.OpenWrite("file", "new.bin", NestedDocuments.Create(1, Limit - 1))) stream.WriteByte(7);
            NestedDocuments.Depth(db.FileStorage.FindById("file").Metadata).Should().Be(Limit - 1);
        }

        // A registered serializer decides how deep the metadata is in the file record.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Refused_file_record_of_a_registered_serializer_keeps_the_stored_file(bool direct)
        {
            var ordinary = new BsonMapper();
            var mapper = new BsonMapper();
            mapper.RegisterType<LiteFileInfo<string>>(file =>
            {
                var record = ordinary.ToDocument(file);
                record["metadata"] = new BsonDocument { ["wrapped"] = record["metadata"] };
                return record;
            }, value =>
            {
                var record = new BsonDocument(value.AsDocument.GetElements().ToDictionary(x => x.Key, x => x.Value));
                record["metadata"] = record["metadata"]["wrapped"];
                return ordinary.ToObject<LiteFileInfo<string>>(record);
            });
            using var db = new LiteDatabase(new MemoryStream(), mapper);
            db.FileStorage.Upload("file", "old.bin", new MemoryStream(new byte[] { 1, 2, 3 }));

            Action write = () =>
            {
                var metadata = NestedDocuments.Create(1, Limit - 1);
                if (!direct) { db.FileStorage.OpenWrite("file", "new.bin", metadata).Dispose(); return; }
                var file = db.FileStorage.FindById("file");
                file.Metadata = metadata;
                file.OpenWrite().Dispose();
            };
            write.Should().Throw<LiteException>().Which.ErrorCode.Should().Be(LiteException.DOCUMENT_MAX_DEPTH);

            var read = new MemoryStream();
            db.FileStorage.Download("file", read).Filename.Should().Be("old.bin");
            read.ToArray().Should().Equal(1, 2, 3);

            using (var stream = db.FileStorage.OpenWrite("file", "new.bin", NestedDocuments.Create(1, Limit - 2))) stream.WriteByte(7);
            NestedDocuments.Depth(db.FileStorage.FindById("file").Metadata).Should().Be(Limit - 2);
        }

        // Such a serializer may change the metadata in place, so a second call for the same write would change it twice.
        [Fact]
        public void Registered_file_serializer_runs_once_for_each_write()
        {
            var ordinary = new BsonMapper();
            var mapper = new BsonMapper();
            mapper.RegisterType<LiteFileInfo<string>>(file =>
            {
                var record = ordinary.ToDocument(file);
                record["metadata"]["count"] = record["metadata"]["count"].AsInt32 + 1;
                return record;
            }, value => ordinary.ToObject<LiteFileInfo<string>>(value.AsDocument));
            using var db = new LiteDatabase(new MemoryStream(), mapper);

            db.FileStorage.Upload("file", "a.bin", new MemoryStream(new byte[] { 1 }), new BsonDocument { ["count"] = 0 });
            db.FileStorage.FindById("file").Metadata["count"].AsInt32.Should().Be(1);
            db.FileStorage.OpenWrite("file", "a.bin", new BsonDocument { ["count"] = 5 }).Dispose();
            db.FileStorage.FindById("file").Metadata["count"].AsInt32.Should().Be(6);
        }

        // Inside a transaction the refusal acts like the one for any other invalid document.
        [Theory]
        [InlineData("direct")]
        [InlineData("shared")]
        [InlineData("encrypted")]
        public void Open_transaction_ends_as_after_any_other_invalid_document(string mode)
        {
            var results = new[]
            {
                Outcome(mode, new BsonDocument { ["_id"] = BsonValue.MinValue }),
                Outcome(mode, NestedDocuments.Create(100, Limit + 1)),
            };

            results[1].Should().Be(results[0]);
            results[1].Should().EndWith("rows 1,3");
        }

        private static string Outcome(string mode, BsonDocument invalid)
        {
            using var file = new TempFile();
            string outcome;
            using (var db = Open(file, mode))
            {
                var rows = db.GetCollection("rows");
                rows.Insert(Row(1));
                db.BeginTrans().Should().BeTrue();
                rows.Insert(Row(2));
                Action refused = () => rows.Insert(invalid);
                refused.Should().Throw<LiteException>();
                outcome = "commit " + Try(() => db.Commit()) + ", rollback " + Try(() => db.Rollback());
                db.BeginTrans().Should().BeTrue();
                rows.Insert(Row(3));
                db.Commit().Should().BeTrue();
            }

            using (var db = Open(file, mode))
            {
                return outcome + ", rows " + string.Join(",", db.GetCollection("rows").FindAll().Select(x => x["_id"].AsInt32));
            }
        }

        private static string Try(Func<bool> action)
        {
            try { return action().ToString(); }
            catch (LiteException ex) { return "error " + ex.ErrorCode; }
        }

        private static LiteDatabase Open(TempFile file, string mode) => new LiteDatabase(new ConnectionString
        {
            Filename = file.Filename,
            Connection = mode == "shared" ? ConnectionType.Shared : ConnectionType.Direct,
            Password = mode == "encrypted" ? "secret" : null
        });

        private static BsonDocument Row(int id) => new BsonDocument { ["_id"] = id, ["name"] = "row" + id };

        private static string Text(int id) => Row(id).ToString();

        private static List<string> Rows(LiteDatabase db) => db.GetCollection("rows").FindAll().Select(x => x.ToString()).ToList();
    }
}
