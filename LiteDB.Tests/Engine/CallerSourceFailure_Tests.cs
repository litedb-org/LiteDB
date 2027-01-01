using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Engine
{
    /// <summary>
    /// An error of the caller's own document source is not a failure of the database: the operation is rolled
    /// back and the engine goes on, whatever type the exception has. A real storage failure still stops it,
    /// also one that happens inside the source.
    /// </summary>
    public class CallerSourceFailure_Tests
    {
        public enum Fault { FirstMoveNext, AfterDocuments, AfterSafepoint, GetEnumerator, Dispose }

        /// <summary>A caller's source that fails at one point of the enumerator contract.</summary>
        private sealed class FailingSource<T> : IEnumerable<T>, IEnumerator<T>
        {
            private readonly Func<int, T> _item;
            private readonly Exception _error;
            private readonly Fault _fault;
            private readonly int _count;
            private int _index = -1;

            public FailingSource(Func<int, T> item, Fault fault, Exception error)
            {
                _item = item;
                _fault = fault;
                _error = error;
                _count = fault == Fault.FirstMoveNext ? 0 : fault == Fault.AfterSafepoint ? 2500 : 5;
            }

            public IEnumerator<T> GetEnumerator() => _fault == Fault.GetEnumerator ? throw _error : this;
            IEnumerator IEnumerable.GetEnumerator() => this.GetEnumerator();
            public T Current => _item(_index);
            object IEnumerator.Current => this.Current;
            public void Reset() => throw new NotSupportedException();
            public void Dispose() { if (_fault == Fault.Dispose) throw _error; }

            public bool MoveNext()
            {
                if (++_index < _count) return true;
                return _fault == Fault.Dispose ? false : throw _error;
            }
        }

        public static IEnumerable<object[]> Operations() =>
            from operation in new[] { "insert", "upsert", "update", "delete" }
            from fault in (Fault[])Enum.GetValues(typeof(Fault))
            select new object[] { operation, fault };

        private static BsonDocument Doc(int id, string value) => new BsonDocument { ["_id"] = id, ["v"] = value, ["pad"] = new byte[3000] };

        private static Exception Error(string kind) => kind switch
        {
            "file" => new FileNotFoundException("caller's file"),
            "stream" => new EndOfStreamException("caller's stream"),
            "database" => LiteException.InvalidDatafileState("caller's other database"),
            _ => new IOException("caller's disk")
        };

        private static void Run(ILiteEngine engine, string operation, Fault fault, Exception error)
        {
            switch (operation)
            {
                case "insert": engine.Insert("col", new FailingSource<BsonDocument>(i => Doc(100_000 + i, "new"), fault, error), BsonAutoId.Int32); break;
                case "upsert": engine.Upsert("col", new FailingSource<BsonDocument>(i => Doc(1 + i, "new"), fault, error), BsonAutoId.Int32); break;
                case "update": engine.Update("col", new FailingSource<BsonDocument>(i => Doc(1 + i, "new"), fault, error)); break;
                default: engine.Delete("col", new FailingSource<BsonValue>(i => 1 + i, fault, error)); break;
            }
        }

        private static void VerifyOriginal(ILiteDatabase db, int count = 3000)
        {
            var rows = db.GetCollection("col").FindAll().ToArray();
            rows.Select(x => x["_id"].AsInt32).Should().Equal(Enumerable.Range(1, count));
            rows.Should().OnlyContain(x => x["v"].AsString == "old");
            db.GetCollection("col").Count("v = 'old'").Should().Be(count);
            db.GetCollection("col").Count("v = 'new'").Should().Be(0);
        }

        [Theory]
        [MemberData(nameof(Operations))]
        public void A_failing_source_rolls_back_and_the_database_goes_on(string operation, Fault fault)
        {
            using var file = new TempFile();
            using (var engine = new LiteEngine(new EngineSettings { Filename = file.Filename }))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                var col = db.GetCollection("col");
                col.EnsureIndex("v");
                col.Insert(Enumerable.Range(1, 3000).Select(i => Doc(i, "old")));

                foreach (var kind in new[] { "io", "file", "stream", "database" })
                {
                    var error = Error(kind);
                    Action run = () => Run(engine, operation, fault, error);
                    run.Should().Throw<Exception>().Which.Should().BeSameAs(error);
                    VerifyOriginal(db);
                }

                col.Insert(Doc(3001, "old"));
                db.Checkpoint();
                VerifyOriginal(db, 3001);
            }

            using var reopened = new LiteDatabase(file.Filename);
            VerifyOriginal(reopened, 3001);
        }

        [Theory]
        [InlineData(ConnectionType.Direct, null)]
        [InlineData(ConnectionType.Direct, "secret")]
        [InlineData(ConnectionType.Shared, null)]
        [InlineData(ConnectionType.Shared, "secret")]
        public void A_failing_source_ends_an_explicit_transaction_and_a_new_one_works(ConnectionType connection, string password)
        {
            using var file = new TempFile();
            var settings = new ConnectionString { Filename = file.Filename, Connection = connection, Password = password };
            using (var db = new LiteDatabase(settings))
            {
                var col = db.GetCollection("col");
                col.Insert(Doc(1, "old"));

                db.BeginTrans().Should().BeTrue();
                col.Insert(Doc(2, "old"));
                Action insert = () => col.Insert(new FailingSource<BsonDocument>(i => Doc(10 + i, "new"), Fault.AfterDocuments, Error("file")));
                insert.Should().Throw<FileNotFoundException>().WithMessage("caller's file");
                db.Rollback().Should().BeFalse("the failed operation already rolled the transaction back");
                VerifyOriginal(db, 1);

                db.BeginTrans().Should().BeTrue();
                col.Insert(Doc(2, "old"));
                db.Commit().Should().BeTrue();
                VerifyOriginal(db, 2);
            }

            using var reopened = new LiteDatabase(settings);
            VerifyOriginal(reopened, 2);
        }

        [Fact]
        public void A_source_that_fails_in_its_mapper_does_not_stop_the_database()
        {
            var mapper = new BsonMapper();
            mapper.RegisterType<Uri>(uri => throw new IOException("caller's serializer"), value => null);
            using var db = new LiteDatabase(new MemoryStream(), mapper);
            var col = db.GetCollection<Row>("rows");

            Action many = () => col.Insert(new[] { new Row { Id = 1 }, new Row { Id = 2, Link = new Uri("http://localhost") } });

            many.Should().Throw<Exception>();
            col.Count().Should().Be(0);
            col.Insert(new Row { Id = 3 });
            col.Count().Should().Be(1);
        }

        public class Row
        {
            public int Id { get; set; }
            public Uri Link { get; set; }
        }

        [Fact]
        public void A_source_reading_another_stopped_database_does_not_stop_this_one()
        {
            using var file = new TempFile();
            using var otherEngine = new LiteEngine(new EngineSettings { DataStream = new MemoryStream() });
            using var engine = new LiteEngine(new EngineSettings { Filename = file.Filename });
            otherEngine.Insert("source", Enumerable.Range(1, 3000).Select(i => Doc(i, "old")).ToArray(), BsonAutoId.Int32);
            otherEngine.Checkpoint();
            engine.Insert("col", new[] { Doc(1, "old") }, BsonAutoId.Int32);
            using var other = new LiteDatabase(otherEngine, disposeOnClose: false);
            using var db = new LiteDatabase(engine, disposeOnClose: false);

            IEnumerable<BsonDocument> copy()
            {
                yield return Doc(2, "new");
                otherEngine.SimulateDiskWriteFail = _ => throw new IOException("other disk");
                other.GetCollection("source").Insert(Doc(5000, "old"));
            }
            Action run = () => db.GetCollection("col").Insert(copy());

            run.Should().Throw<IOException>();
            Action useOther = () => other.GetCollection("source").Count();
            useOther.Should().Throw<IOException>("the other database lost its disk");
            VerifyOriginal(db, 1);
            db.GetCollection("col").Insert(Doc(2, "old"));
            VerifyOriginal(db, 2);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_storage_failure_inside_the_source_still_stops_the_database(bool wrapped)
        {
            using var file = new TempFile();
            using (var engine = new LiteEngine(new EngineSettings { Filename = file.Filename }))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                var col = db.GetCollection("col");
                col.Insert(Doc(1, "old"));

                IEnumerable<BsonDocument> source()
                {
                    yield return Doc(2, "new");
                    engine.SimulateDiskWriteFail = _ => throw new IOException("own disk");
                    try { db.GetCollection("other").Insert(Enumerable.Range(1, 5000).Select(i => Doc(i, "new"))); }
                    catch (IOException ex) when (wrapped) { throw new InvalidOperationException("wrapped", ex); }
                }
                Action run = () => col.Insert(source());

                run.Should().Throw<Exception>();
                Action use = () => col.Count();
                use.Should().Throw<IOException>().WithMessage("Engine closed after an I/O failure*");
            }

            using var reopened = new LiteDatabase(file.Filename);
            VerifyOriginal(reopened, 1);
            reopened.CollectionExists("other").Should().BeFalse();
        }

        [Fact]
        public void A_storage_failure_of_the_insert_itself_still_stops_the_database()
        {
            using var file = new TempFile();
            using var engine = new LiteEngine(new EngineSettings { Filename = file.Filename });
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            db.GetCollection("col").Insert(Doc(1, "old"));
            engine.SimulateDiskWriteFail = _ => throw new IOException("own disk");

            Action run = () => db.GetCollection("col").Insert(Enumerable.Range(2, 5000).Select(i => Doc(i, "new")));

            run.Should().Throw<IOException>();
            Action use = () => db.GetCollection("col").Count();
            use.Should().Throw<IOException>().WithMessage("Engine closed after an I/O failure*");
        }

        [Theory]
        [InlineData(0)]
        [InlineData(3)]
        public void A_failing_read_transform_does_not_stop_the_database(int failAt)
        {
            var seen = 0;
            var fail = false;
            using var engine = new LiteEngine(new EngineSettings
            {
                DataStream = new MemoryStream(),
                ReadTransform = (_, value) => fail && seen++ == failAt ? throw new IOException("caller's transform") : value
            });
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            db.GetCollection("col").Insert(Enumerable.Range(1, 5).Select(i => Doc(i, "old")));
            fail = true;

            Action read = () => db.GetCollection("col").FindAll().ToArray();

            read.Should().Throw<IOException>().WithMessage("caller's transform");
            fail = false;
            VerifyOriginal(db, 5);
        }

        [Theory]
        [InlineData("json")]
        [InlineData("csv")]
        public void An_external_file_that_cannot_be_read_does_not_stop_the_database(string format)
        {
            using var file = new TempFile();
            using var external = new TempFile();
            using var db = new LiteDatabase(file.Filename);
            db.GetCollection("col").Insert(Doc(1, "old"));
            var missing = external.Filename.Replace('\\', '/') + ".missing." + format;

            foreach (var sql in new[] { $"SELECT $ FROM $file('{missing}')", $"SELECT $ INTO copied FROM $file('{missing}')" })
            {
                Action read = () => db.Execute(sql).ToArray();
                read.Should().Throw<FileNotFoundException>();
                VerifyOriginal(db, 1);
            }

            db.CollectionExists("copied").Should().BeFalse();
        }

        [Theory]
        [InlineData("json")]
        [InlineData("csv")]
        public void An_external_file_that_cannot_be_written_does_not_stop_the_database(string format)
        {
            using var external = new TempFile();
            using var db = new LiteDatabase(":memory:");
            db.GetCollection("col").Insert(Doc(1, "old"));
            var target = external.Filename.Replace('\\', '/') + "." + format;
            File.WriteAllText(target, "keep");
            try
            {
                Action write = () => db.Execute($"SELECT _id INTO $file('{target}') FROM col").ToArray();
                write.Should().Throw<IOException>("the file exists and may not be overwritten");
                VerifyOriginal(db, 1);
                File.ReadAllText(target).Should().Be("keep");
            }
            finally { File.Delete(target); }
        }
    }
}
