using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Tests.Utils;
using Xunit;

namespace LiteDB.Tests.Engine
{
    /// <summary>
    /// The names of all collections share one area of the header page. Open transactions count with the names they will add.
    /// </summary>
    public class Issue3282_CollectionSpace_Tests
    {
        // 5 bytes of the document, 6 per entry beside its name
        private const int NAME = 74;
        private const int FITTING = (HeaderPage.COLLECTIONS_SIZE - 5) / (NAME + 6);

        private static string Name(int i, char kind = 'c') => (kind + i.ToString()).PadRight(NAME, '_');

        private static void Create(ILiteDatabase db, string name) => db.GetCollection(name).Insert(new BsonDocument { ["_id"] = 1 });

        private static void ShouldBeRefused(Action action) =>
            action.Should().Throw<LiteException>().Which.ErrorCode.Should().Be(LiteException.INVALID_COLLECTION_NAME);

        private static int Reserved(LiteEngine engine)
        {
            var any = BindingFlags.Instance | BindingFlags.NonPublic;
            var header = typeof(LiteEngine).GetField("_header", any).GetValue(engine);
            return (int)typeof(HeaderPage).GetField("_reservedCollectionBytes", any).GetValue(header);
        }

        [Fact]
        public void A_transaction_with_too_many_names_is_refused_before_its_commit()
        {
            using var file = new TempFile();
            using (var engine = new LiteEngine(file.Filename))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                Create(db, "before");
                db.BeginTrans();
                var created = 0;
                ShouldBeRefused(() => { for (; created < 400; created++) Create(db, Name(created)); });
                created.Should().BeInRange(FITTING - 2, FITTING);
                db.Rollback();
                Reserved(engine).Should().Be(0);

                Create(db, "after");
                db.GetCollectionNames().Should().BeEquivalentTo("before", "after");
            }

            using var reopened = new LiteDatabase(file.Filename);
            reopened.GetCollection("after").Count().Should().Be(1);
            reopened.GetCollection("before").Count().Should().Be(1);
        }

        [Fact]
        public void One_transaction_can_fill_the_header_page_and_the_file_can_be_rebuilt()
        {
            using var file = new TempFile();
            var names = Enumerable.Range(0, FITTING).Select(i => Name(i)).ToList();
            // Nothing is left: the last name takes the remaining bytes.
            var rest = HeaderPage.COLLECTIONS_SIZE - 5 - FITTING * (NAME + 6);
            names[0] = names[0] + new string('_', rest);

            using (var engine = new LiteEngine(file.Filename))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                db.BeginTrans();
                foreach (var name in names) Create(db, name);
                db.Commit();
                Reserved(engine).Should().Be(0);
                ShouldBeRefused(() => Create(db, "x"));
            }

            using (var db = new LiteDatabase(file.Filename))
            {
                db.GetCollectionNames().Should().BeEquivalentTo(names);
                db.Rebuild();
                db.GetCollectionNames().Should().BeEquivalentTo(names);
                names.Should().OnlyContain(name => db.GetCollection(name).Count() == 1);
                db.DropCollection(names[1]).Should().BeTrue();
                Create(db, "x");
            }
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void Names_of_another_open_transaction_count_until_it_ends(bool commit)
        {
            using var file = new TempFile();
            using var engine = new LiteEngine(file.Filename);
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            Create(db, "old");

            var committed = new List<string> { "old" };
            db.BeginTrans();
            for (var i = 0; i < FITTING - 3; i++) Create(db, Name(i));

            OtherThread.Run(() =>
            {
                ShouldBeRefused(() => { for (var i = 0; i < 10; i++) { Create(db, Name(i, 'o')); committed.Add(Name(i, 'o')); } });
                ShouldBeRefused(() => db.RenameCollection("old", Name(0, 'r') + Name(1, 'r') + Name(2, 'r')));
                db.RenameCollection("old", "new").Should().BeTrue();
                committed[0] = "new";
            });

            if (commit) db.Commit().Should().BeTrue();
            else db.Rollback().Should().BeTrue();
            if (commit) committed.AddRange(Enumerable.Range(0, FITTING - 3).Select(i => Name(i)));

            Reserved(engine).Should().Be(0);
            db.GetCollectionNames().Should().BeEquivalentTo(committed);
            if (!commit) for (var i = 0; i < FITTING - 5; i++) Create(db, Name(i, 'z'));
            engine.Checkpoint();
            db.GetCollection("new").Count().Should().Be(1);
        }

        private static HeaderPage NewHeader() => new HeaderPage(new PageBuffer(new byte[Constants.PAGE_SIZE], 0, 0), 0);

        [Fact]
        public void A_rename_counts_the_old_name_as_it_is_stored()
        {
            // Two bytes in upper case, three in lower case
            var header = NewHeader();
            header.InsertCollection(new string('\u023A', 10), 1);
            var transaction = new TransactionPages();
            header.TryReserveCollection(transaction, new string('x', 50), new string('\u2C65', 10)).Should().BeTrue();
            transaction.ReservedCollectionBytes.Should().Be(30);
        }

        [Fact]
        public void A_transaction_ends_while_a_commit_publishes_new_collections()
        {
            using var file = new TempFile();
            using var engine = new LiteEngine(file.Filename);
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            db.GetCollection("rows").Insert(Enumerable.Range(0, 10).Select(i => new BsonDocument { ["_id"] = i }));
            var header = (HeaderPage)typeof(LiteEngine).GetField("_header", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(engine);
            var transaction = new TransactionPages();
            header.TryReserveCollection(transaction, "name").Should().BeTrue();

            using var opened = new ManualResetEventSlim();
            using var locked = new ManualResetEventSlim();
            var ended = new Thread(() =>
            {
                using (var rows = db.GetCollection("rows").FindAll().GetEnumerator())
                {
                    rows.MoveNext();
                    opened.Set();
                    locked.Wait();
                }
                header.ReleaseReservedCollections(transaction);
            }) { IsBackground = true };
            ended.Start();
            opened.Wait();

            // A commit that changes the collections holds this lock while it writes and syncs the log.
            bool inTime;
            lock (header.PublicationLock)
            {
                locked.Set();
                inTime = ended.Join(TimeSpan.FromSeconds(30));
            }

            ended.Join();
            inTime.Should().BeTrue();

            Reserved(engine).Should().Be(0);
        }
    }
}
