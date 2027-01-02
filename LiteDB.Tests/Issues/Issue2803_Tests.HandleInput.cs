using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Issues
{
    public partial class Issue2803_Tests
    {
        public static IEnumerable<object[]> HandleInputs() =>
            from statement in new[] { "insert", "update", "upsert", "delete" }
            from cause in new[] { "sequence", "statement", "mapper" }
            where cause != "mapper" || statement != "delete"
            from shared in new[] { false, true }
            select new object[] { statement, cause, shared };

        /// <summary>
        /// A statement of a transaction handle fails, because of the caller's documents, their conversion or the statement
        /// itself, and then the documents cannot be ended: the first error is thrown, and nothing of the handle is saved.
        /// </summary>
        [Theory]
        [MemberData(nameof(HandleInputs))]
        public void Failed_end_of_the_input_of_a_handle_does_not_hide_the_first_error(string statement, string cause, bool shared)
        {
            using var file = new Database(null);
            file.Seed();
            var first = new FormatException("the first error");
            var end = new InvalidOperationException("injected failure of the source");
            using (var engine = shared ? new SharedEngine(file.Settings()) : (ILiteEngine)new LiteEngine(file.Settings()))
            using (var db = new LiteDatabase(engine, InputMapper(first), disposeOnClose: false))
            {
                Exception failure;
                using (var transaction = db.BeginTransaction())
                    failure = Record.Exception(() => RunWithInput(transaction, statement, cause, first, end));

                failure.Should().NotBeNull().And.NotBeSameAs(end);
                if (cause == "sequence") failure.Should().BeSameAs(first);
                if (cause == "mapper") failure.InnerException.Should().BeSameAs(first);
                Attached(failure, end, "LiteDB.InputRelease");
                // An end that fails alone is the first error.
                using (var transaction = db.BeginTransaction())
                    Record.Exception(() => transaction.GetCollection("rows").Insert(new FailingEnd<BsonDocument>(Row(9), null, end)))
                        .Should().BeSameAs(end);
            }
            file.Verify();
        }

        /// <summary>The documents of a handle's statement throw an error of LiteDB's own when they end. They are code of the caller, so the engine goes on.</summary>
        [Theory]
        [InlineData("insert", "sequence")]
        [InlineData("insert", "statement")]
        [InlineData("insert", "mapper")]
        [InlineData("update", "sequence")]
        [InlineData("upsert", "sequence")]
        [InlineData("delete", "sequence")]
        public void Error_at_the_end_of_the_input_of_a_handle_does_not_stop_the_engine(string statement, string cause)
        {
            var first = new FormatException("the first error");
            var damage = LiteException.InvalidDatafileState("injected damage");
            using var engine = new LiteEngine(new EngineSettings { DataStream = new MemoryStream(), LogStream = new MemoryStream() });
            engine.EnsureIndex("rows", "key", "$.key", true);
            engine.Insert("rows", new[] { Row(1), Row(2) }, BsonAutoId.Int32);
            using var db = new LiteDatabase(engine, InputMapper(first), disposeOnClose: false);
            using (var transaction = db.BeginTransaction())
            {
                var failure = Record.Exception(() => RunWithInput(transaction, statement, cause, first, damage));

                failure.Should().NotBeNull().And.NotBeSameAs(damage);
                Attached(failure, damage, "LiteDB.InputRelease");
            }
            engine.Insert("rows", new[] { Row(3) }, BsonAutoId.Int32).Should().Be(1);
            db.GetCollection("rows").Count().Should().Be(3, "nothing of the handle is saved");
        }

        /// <summary>The documents are a real query, of the handle or of the database, over a page that turns out damaged.</summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void Damage_read_by_an_input_query_of_a_handle_stops_the_engine(bool ownQuery)
        {
            var damage = LiteException.InvalidDatafileState("injected damage");
            DamagedQuery(damage, (engine, db, transaction) =>
            {
                // Started before the statement: inside it only open results of the handle may be read on.
                using var documents = (ownQuery ? transaction.GetCollection("source") : db.GetCollection("source")).FindAll().GetEnumerator();
                documents.MoveNext().Should().BeTrue();
                IEnumerable<BsonDocument> Input()
                {
                    yield return documents.Current;
                    engine.SimulateDiskReadFail = _ => throw damage;
                    while (documents.MoveNext()) yield return documents.Current;
                }

                var failure = Record.Exception(() => transaction.GetCollection("target").Insert(Input()));

                engine.SimulateDiskReadFail = null;
                failure.Should().BeSameAs(damage);
            });
        }

        /// <summary>The statement fails on a document of a query, and the release of that query finds damage.</summary>
        [Fact]
        public void Damage_at_the_release_of_an_input_query_of_a_handle_stops_the_engine()
        {
            var damage = LiteException.InvalidDatafileState("injected damage");
            DamagedQuery(damage, (engine, db, transaction) =>
            {
                transaction.GetCollection("target").Insert(Row(1));
                var hits = FailRelease(engine, damage);

                var failure = Record.Exception(() => transaction.GetCollection("target").Insert(db.GetCollection("source").FindAll()));

                hits().Should().BeGreaterThan(0);
                failure.Should().BeOfType<LiteException>().Which.ErrorCode.Should().Be(LiteException.INDEX_DUPLICATE_KEY);
                Attached(failure, damage, "LiteDB.InputRelease");
            });
        }

        private static void DamagedQuery(Exception damage, Action<LiteEngine, LiteDatabase, ILiteTransaction> statement)
        {
            using var file = new Database(null);
            using (var seed = new LiteDatabase(new LiteEngine(file.Settings())))
                seed.GetCollection("source").Insert(Enumerable.Range(1, 500).Select(id => Row(id, 7000)));
            using (var engine = new LiteEngine(file.Settings()))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                using (var transaction = db.BeginTransaction()) statement(engine, db, transaction);
                Record.Exception(() => engine.Insert("target", new[] { Row(1000) }, BsonAutoId.Int32)).Should().NotBeNull("the engine stopped")
                    .And.Subject.ToString().Should().Contain(damage.Message);
            }
            TempFile.ReadAllBytesShared(file.Filename)[HeaderPage.P_INVALID_DATAFILE_STATE].Should().Be(1);
        }

        // The mapper of its own: the default one is shared with every other test.
        private static BsonMapper InputMapper(Exception first)
        {
            var mapper = new BsonMapper();
            mapper.RegisterType<Guid>(value => throw first, value => Guid.Empty);
            return mapper;
        }

        private static void RunWithInput(ILiteTransaction transaction, string statement, string cause, Exception first, Exception end)
        {
            var next = cause == "sequence" ? first : null;
            if (cause == "mapper")
            {
                var mapped = transaction.GetCollection<Mapped>("rows");
                var entities = new FailingEnd<Mapped>(new Mapped { Id = 1 }, null, end);
                if (statement == "insert") mapped.Insert(entities);
                else if (statement == "update") mapped.Update(entities);
                else mapped.Upsert(entities);
                return;
            }
            var rows = transaction.GetCollection("rows");
            if (statement == "insert") rows.Insert(new FailingEnd<BsonDocument>(Row(cause == "statement" ? 1 : 9), next, end));
            else if (statement == "update") rows.Update(new FailingEnd<BsonDocument>(cause == "statement" ? Unique(1, 2) : Row(1), next, end));
            else if (statement == "upsert") rows.Upsert(new FailingEnd<BsonDocument>(cause == "statement" ? Unique(1, 2) : Row(1), next, end));
            // No public call of a handle passes a sequence of ids on to its engine.
            else
            {
                var handle = (LiteTransaction)transaction;
                var ids = new FailingEnd<BsonValue>(cause == "statement" ? null : 1, next, end);
                handle.Run(() => new TransactionEngine(handle).Delete("rows", ids));
            }
        }

        /// <summary>One item, then maybe an error; the end fails always. Not an iterator, which would end itself.</summary>
        private sealed class FailingEnd<T> : IEnumerable<T>, IEnumerator<T>
        {
            private readonly Exception _next, _end;
            private bool _read;
            internal FailingEnd(T item, Exception next, Exception end) { Current = item; _next = next; _end = end; }
            public T Current { get; }
            object IEnumerator.Current => Current;
            public bool MoveNext()
            {
                if (!_read) return _read = true;
                if (_next != null) throw _next;
                return false;
            }
            public void Dispose() => throw _end;
            public void Reset() => throw new NotSupportedException();
            public IEnumerator<T> GetEnumerator() => this;
            IEnumerator IEnumerable.GetEnumerator() => this;
        }
    }
}
