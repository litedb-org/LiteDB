using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using LiteDB.Engine;
using LiteDB.Tests.Mapper;
using LiteDB.Vector;
using Xunit;

namespace LiteDB.Tests.Engine
{
    /// <summary>
    /// A generated collection of a transaction handle follows the rules of the handle's ordinary typed collection:
    /// same results, same isolation, same lifetime. Only its own misuse is refused without ending the handle.
    /// </summary>
    public class TransactionHandleGenerated_Tests : IDisposable
    {
        public void Dispose() => ReadRecord.OnSet = null;

        private static LiteDatabase Open(string file, bool shared, CompactStorageMode mode = CompactStorageMode.Legacy, BsonMapper mapper = null)
        {
            mapper ??= ReadRecord.Mapper(true);
            mapper.EmptyStringToNull = mapper.TrimWhitespace = false; // the hand-written map leaves strings as they are
            return new LiteDatabase(new ConnectionString
            {
                Filename = file, Connection = shared ? ConnectionType.Shared : ConnectionType.Direct, CompactStorage = mode
            }, mapper);
        }

        private static ILiteCollection<ReadRecord> Rows(ILiteTransaction transaction, bool generated) => generated
            ? transaction.GetGeneratedCollection<ReadRecord>("records")
            : transaction.GetCollection<ReadRecord>("records");

        private static string Describe(object result) => result switch
        {
            null => "null",
            ReadRecord record => record.Describe(),
            BsonValue value => value.Type + JsonSerializer.Serialize(value),
            string text => text,
            System.Collections.IEnumerable items => "[" + string.Join("\n", items.Cast<object>().Select(Describe)) + "]",
            _ => result.ToString()
        };

        // Rows with the same index key have no defined order, so nothing here depends on it.
        private static readonly Func<ILiteCollection<ReadRecord>, object>[] Operations =
        {
            c => c.Name, c => c.AutoId, c => c.Count(), c => c.LongCount("Score = 3"), c => c.Exists("_id = 7"),
            c => c.Insert(ReadRecord.Create(200)),
            c => { var record = ReadRecord.Create(0); var id = c.Insert(record); return id + "/" + record.Id; },
            c => { c.Insert(300, ReadRecord.Create(5)); return c.FindById(300); },
            c => c.Insert(new[] { ReadRecord.Create(301), ReadRecord.Create(302) }),
            c => c.InsertBulk(Enumerable.Range(400, 7).Select(ReadRecord.Create), 3),
            c => { var record = ReadRecord.Create(2); record.Name = "changed"; return c.Update(record); },
            c => c.Update(3, ReadRecord.Create(9)), c => c.Update(ReadRecord.Create(9999)),
            c => c.Update(new[] { ReadRecord.Create(4), ReadRecord.Create(5) }),
            c => c.Upsert(ReadRecord.Create(6)), c => c.Upsert(ReadRecord.Create(500)), c => c.Upsert(501, ReadRecord.Create(1)),
            c => c.UpdateMany("{ Name: UPPER(Name) }", "_id < 4"),
            c => c.EnsureIndex("score", "Score"), c => c.EnsureIndex(x => x.Ratio), c => c.DropIndex("Ratio"),
            c => c.FindById(2), c => c.FindById(12345), c => c.FindOne("_id = 23"), c => c.FindOne(x => x.Id == 24),
            c => c.FindAll().ToList(), c => c.Find("Score = 3").OrderBy(x => x.Id), c => c.Find(x => x.Ratio > 6, 2, 5).ToList(),
            c => c.Find(new Query { Limit = 4 }).ToList(), c => c.Query().OrderBy("Name").ThenByDescending("_id").Skip(3).Limit(9).ToList(),
            c => c.Query().Where(x => x.Flag).OrderByDescending(x => x.Score).ThenBy(x => x.Id).ToArray(), c => c.Query().ForUpdate().First(),
            c => c.Query().Select(x => x.Score).ToList(), c => c.Query().Where("_id = 8").Single(), c => c.Query().ToDocuments().ToList(),
            c => { using var reader = c.Query().Where("_id < 5").ExecuteReader(); var rows = new List<BsonValue>(); while (reader.Read()) rows.Add(reader.Current); return rows; },
            c => c.Min(), c => c.Max("Score"), c => c.Min(x => x.Score), c => c.Max(x => x.Name), c => c.Query().Into("copies"),
            c => c.Delete(1), c => c.DeleteMany("Score = 5"), c => c.DeleteMany(x => x.Score == 6), c => c.Count(), c => c.FindAll().ToList(),
            c => c.DeleteAll(), c => c.Count()
        };

        public static IEnumerable<object[]> Forms() =>
            from shared in new[] { false, true }
            from mode in new[] { CompactStorageMode.Legacy, CompactStorageMode.Compact }
            select new object[] { shared, mode };

        [Theory]
        [MemberData(nameof(Forms))]
        public void Every_operation_returns_what_the_ordinary_typed_collection_returns(bool shared, CompactStorageMode mode)
        {
            string[] Run(bool generated)
            {
                using var file = new TempFile();
                using var db = Open(file, shared, mode);
                db.GetGeneratedCollection<ReadRecord>("records").Insert(Enumerable.Range(1, 40).Select(ReadRecord.Create));
                using var transaction = db.BeginTransaction();
                var rows = Rows(transaction, generated);
                var results = Operations.Select(operation => Describe(operation(rows))).ToList();
                rows.Insert(Enumerable.Range(1, 3).Select(ReadRecord.Create));
                transaction.Commit();
                results.Add(Describe(db.GetCollection("records").FindAll().ToList()));
                results.Add(Describe(db.GetCollection("copies").FindAll().ToList()));
                return results.ToArray();
            }

            var expected = Run(generated: false);
            var actual = Run(generated: true);
            for (var i = 0; i < expected.Length; i++) Assert.True(expected[i] == actual[i], $"operation {i}:\n{expected[i]}\n---\n{actual[i]}");
        }

        [Theory]
        [MemberData(nameof(Forms))]
        public void Entities_are_read_without_documents(bool shared, CompactStorageMode mode)
        {
            var direct = 0;
            var mapper = ReadRecord.Mapper(true, (reader, options) => { direct++; return ReadRecord.Read(reader, options); });
            using var file = new TempFile();
            using var db = Open(file, shared, mode, mapper);
            using var transaction = db.BeginTransaction();
            var rows = Rows(transaction, true);
            rows.Insert(Enumerable.Range(1, 30).Select(ReadRecord.Create));

            Assert.Equal(7, rows.FindById(7).Id);
            Assert.Equal(1, direct);
            Assert.Equal(30, rows.FindAll().Count());
            Assert.Equal(3, rows.Query().Where("Score = 3").OrderBy("Name").ToList().Count);
            Assert.Equal(34, direct);
            Assert.Equal(30, rows.Query().ToDocuments().Count(document => document["Name"].IsString));
            Assert.Equal(34, direct);
        }

        [Theory]
        [InlineData(false, true)]
        [InlineData(false, false)]
        [InlineData(true, true)]
        public void Changes_are_isolated_until_completion_and_bound_objects_end_with_it(bool shared, bool commit)
        {
            using var file = new TempFile();
            using (var db = Open(file, shared))
            {
                var outside = db.GetGeneratedCollection<ReadRecord>("records");
                outside.Insert(ReadRecord.Create(1));
                using var transaction = db.BeginTransaction();
                ILiteCollection<ReadRecord> rows = null;
                TransactionHandle_Tests.OnThread(() => rows = Rows(transaction, true));
                TransactionHandle_Tests.OnThread(() => rows.Insert(ReadRecord.Create(2)));
                TransactionHandle_Tests.OnThread(() => Assert.Equal(2, rows.Count()));
                if (!shared) TransactionHandle_Tests.OnThread(() => Assert.Equal(1, outside.Count()));

                var query = rows.Query().OrderBy("_id");
                var enumerator = query.ToEnumerable().GetEnumerator();
                Assert.True(enumerator.MoveNext());
                Assert.Throws<InvalidOperationException>(transaction.Commit); // an open reader keeps the handle active
                Assert.Equal(1, enumerator.Current.Id);
                TransactionHandle_Tests.OnThread(() => { Assert.True(enumerator.MoveNext()); enumerator.Dispose(); });
                if (commit) transaction.Commit(); else transaction.Rollback();

                Assert.Throws<InvalidOperationException>(() => rows.Count());
                Assert.Throws<InvalidOperationException>(() => query.ToList());
                Assert.Throws<InvalidOperationException>(() => Rows(transaction, true));
            }
            using (var db = Open(file, shared))
                Assert.Equal(commit ? new[] { 1, 2 } : new[] { 1 }, db.GetGeneratedCollection<ReadRecord>("records").FindAll().Select(r => r.Id).OrderBy(id => id));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void An_exception_of_a_setter_ends_the_handle_like_in_the_ordinary_collection(bool generated)
        {
            using var file = new TempFile();
            using var db = Open(file, false);
            db.GetGeneratedCollection<ReadRecord>("records").Insert(Enumerable.Range(1, 9).Select(ReadRecord.Create));
            foreach (var read in new Action<ILiteCollection<ReadRecord>>[] { c => c.FindById(5), c => c.FindAll().ToList(), c => c.Query().OrderBy("Name").ToArray() })
            {
                using var transaction = db.BeginTransaction();
                var rows = Rows(transaction, generated);
                rows.Insert(ReadRecord.Create(10));
                var error = new IOException("disk of the user");
                Exception nested = null, reentry = null;
                ReadRecord.OnSet = (record, property) =>
                {
                    if (property != nameof(ReadRecord.Score) || record.Id != 5) return;
                    ReadRecord.OnSet = null;
                    nested = Record.Exception(() => db.GetGeneratedCollection<ReadRecord>("records").Count()); // an ordinary collection is independent
                    reentry = Record.Exception(() => rows.Count());
                    throw error;
                };
                Assert.Same(error, Record.Exception(() => read(rows)));
                Assert.Null(nested);
                Assert.IsType<InvalidOperationException>(reentry);
                Assert.Equal(LiteTransactionState.Failed, transaction.State);
            }
            Assert.Equal(9, db.GetGeneratedCollection<ReadRecord>("records").Count());
        }

        private sealed class OtherTransaction : ILiteTransaction
        {
            public LiteTransactionState State => LiteTransactionState.Active;
            public ILiteCollection<T> GetCollection<T>(string name = null, BsonAutoId autoId = BsonAutoId.ObjectId) => throw new Exception("not asked for");
            public ILiteCollection<BsonDocument> GetCollection(string name, BsonAutoId autoId = BsonAutoId.ObjectId) => throw new Exception("not asked for");
            public IEnumerable<string> GetCollectionNames() => throw new Exception("not asked for");
            public bool CollectionExists(string name) => throw new Exception("not asked for");
            public void Commit() { }
            public void Rollback() { }
            public void Dispose() { }
        }

        [Fact]
        public void Misuse_is_refused_clearly_and_leaves_the_transaction_usable()
        {
            var refused = Assert.Throws<NotSupportedException>(() => new OtherTransaction().GetGeneratedCollection<ReadRecord>("records"));
            Assert.Contains(typeof(OtherTransaction).FullName, refused.Message);
            Assert.Throws<ArgumentNullException>(() => ((ILiteTransaction)null).GetGeneratedCollection<ReadRecord>("records"));

            var mapper = ReadRecord.Mapper(true);
            using var db = Open(":memory:", false, mapper: mapper);
            using var transaction = db.BeginTransaction();
            var rows = Rows(transaction, true);
            rows.Insert(ReadRecord.Create(1));
            Assert.Throws<ArgumentNullException>(() => transaction.GetGeneratedCollection<ReadRecord>(null));
            Assert.Throws<ArgumentNullException>(() => transaction.GetGeneratedCollection<ReadRecord>(" "));
            var missing = Assert.Throws<InvalidOperationException>(() => transaction.GetGeneratedCollection<Uri>("records"));
            Assert.Equal(Assert.Throws<InvalidOperationException>(() => db.GetGeneratedCollection<Uri>("records")).Message, missing.Message);
            Assert.Throws<ArgumentException>(() => rows.EnsureIndex("vector", BsonExpression.Create("Tags"), new VectorIndexOptions(2)));

            var resolve = mapper.ResolveFieldName;
            mapper.ResolveFieldName = name => name.ToLowerInvariant();
            Assert.Throws<InvalidOperationException>(() => Rows(transaction, true));
            mapper.ResolveFieldName = resolve;

            Assert.Equal(LiteTransactionState.Active, transaction.State);
            Assert.Equal(1, rows.Count());
            transaction.Commit();
            Assert.Equal(1, db.GetGeneratedCollection<ReadRecord>("records").Count());
        }
    }
}
