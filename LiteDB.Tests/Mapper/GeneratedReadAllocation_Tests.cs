#if NET8_0_OR_GREATER
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;
using Xunit.Abstractions;

namespace LiteDB.Tests.Mapper
{
    /// <summary>
    /// Allocated bytes of reading generated entities. An entity is what the caller asked for; a document and its
    /// values are not.
    /// </summary>
    public class GeneratedReadAllocation_Tests
    {
        private const int Rows = 400;
        private const int Rounds = 64;
        private readonly ITestOutputHelper _output;

        public GeneratedReadAllocation_Tests(ITestOutputHelper output) => _output = output;

        private sealed class Row
        {
            internal static readonly string[] Fields = { "_id", "CustomerName", "TotalScore", "IsEnabled", "ChangedAtTime", "ReferenceKey", "TagValues" };

            public int Id { get; set; }
            public string CustomerName { get; set; }
            public long TotalScore { get; set; }
            public bool IsEnabled { get; set; }
            public DateTime ChangedAtTime { get; set; }
            public Guid ReferenceKey { get; set; }
            public List<string> TagValues { get; set; }

            internal static Row Create(int id, int tags) => new Row
            {
                Id = id, CustomerName = "customer " + (100 + id % 100), TotalScore = id, IsEnabled = true,
                ChangedAtTime = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMinutes(id), ReferenceKey = new Guid(id, 0, 0, new byte[8]),
                TagValues = tags == 0 ? null : Enumerable.Range(10, tags).Select(i => "tag " + i).ToList()
            };

            private static BsonDocument Serialize(Row row, GeneratedExecutionOptions options)
            {
                var document = new BsonDocument
                {
                    ["_id"] = row.Id, ["CustomerName"] = row.CustomerName, ["TotalScore"] = row.TotalScore, ["IsEnabled"] = row.IsEnabled,
                    ["ChangedAtTime"] = row.ChangedAtTime, ["ReferenceKey"] = row.ReferenceKey
                };
                if (row.TagValues != null) document["TagValues"] = new BsonArray(row.TagValues.Select(tag => new BsonValue(tag)));
                return document;
            }

            private static Row Deserialize(BsonDocument document, GeneratedExecutionOptions options)
            {
                var row = new Row
                {
                    Id = document["_id"].AsInt32, CustomerName = document["CustomerName"].AsString, TotalScore = document["TotalScore"].AsInt64,
                    IsEnabled = document["IsEnabled"].AsBoolean, ChangedAtTime = document["ChangedAtTime"].AsDateTime, ReferenceKey = document["ReferenceKey"].AsGuid
                };
                if (document.TryGetValue("TagValues", out var tags))
                {
                    row.TagValues = new List<string>(tags.AsArray.Count);
                    foreach (var tag in tags.AsArray) row.TagValues.Add(tag.AsString);
                }
                return row;
            }

            private static Row Read(GeneratedDocumentReader reader, GeneratedExecutionOptions options)
            {
                var row = new Row
                {
                    Id = reader.ReadInt32(0), CustomerName = reader.ReadString(1), TotalScore = reader.ReadInt64(2),
                    IsEnabled = reader.ReadBoolean(3), ChangedAtTime = reader.ReadDateTime(4), ReferenceKey = reader.ReadGuid(5)
                };
                if (reader.HasValue(6)) row.TagValues = reader.ReadStringList(6);
                return row;
            }

            /// <summary>A database object over an engine, with a map that reads directly or one that only reads documents.</summary>
            internal static LiteDatabase Connect(LiteEngine engine, bool direct)
            {
                var mapper = new BsonMapper();
                var entity = new EntityMapper(typeof(Row));
                entity.Members.Add(new MemberMapper { FieldName = "_id", MemberName = nameof(Id), DataType = typeof(int), UnderlyingType = typeof(int) });
                mapper.RegisterGeneratedEntityMapper(entity);
                mapper.RegisterGeneratedExecutionMap(direct
                    ? new GeneratedEntityMap<Row>(Serialize, Deserialize, Fields, Read)
                    : new GeneratedEntityMap<Row>(Serialize, Deserialize));
                return new LiteDatabase(engine, mapper, disposeOnClose: false);
            }

            internal static LiteEngine Open(CompactStorageMode mode, int tags)
            {
                var engine = new LiteEngine(new EngineSettings { Filename = ":memory:", CompactStorage = mode });
                using var db = Connect(engine, direct: true);
                db.GetGeneratedCollection<Row>("rows").Insert(Enumerable.Range(1, Rows).Select(id => Create(id, tags)));
                GeneratedRead_Tests.CompactStorage(db).Should().Be(mode == CompactStorageMode.Compact);
                return engine;
            }
        }

        // A row owns its entity (88 bytes) and its name (48), with 10 tags also a list, its array and their text (536).
        // Limits lie between the bytes per row before and after the change, given as "before / after".
        [Theory]
        [InlineData(CompactStorageMode.Legacy, 0, "all", 700)] // 1214 / 350
        [InlineData(CompactStorageMode.Compact, 0, "all", 650)] // 1037 / 349
        [InlineData(CompactStorageMode.Legacy, 0, "filter", 750)] // 1225 / 420
        [InlineData(CompactStorageMode.Compact, 0, "filter", 700)] // 1048 / 419
        [InlineData(CompactStorageMode.Legacy, 0, "sort", 3100)] // 3546 / 2682, mostly the sorter
        [InlineData(CompactStorageMode.Legacy, 10, "all", 1700)] // 2719 / 896
        [InlineData(CompactStorageMode.Compact, 10, "all", 1400)] // 2107 / 894
        [InlineData(CompactStorageMode.Legacy, 0, "transaction", 700)]
        [InlineData(CompactStorageMode.Compact, 0, "transaction", 650)]
        public void Row_allocates_little_more_than_its_entity(CompactStorageMode mode, int tags, string operation, long limit)
        {
            using var engine = Row.Open(mode, tags);
            using var db = Row.Connect(engine, direct: true);
            using var transaction = operation == "transaction" ? db.BeginTransaction() : null;
            var rows = transaction?.GetGeneratedCollection<Row>("rows") ?? db.GetGeneratedCollection<Row>("rows");
            var total = 0L;
            void Run()
            {
                var query = rows.Query();
                if (operation == "filter") query = query.Where("TotalScore > 0 AND IsEnabled = true");
                if (operation == "sort") query = query.OrderBy("CustomerName");
                foreach (var row in query.ToEnumerable()) total += row.TotalScore;
            }

            this.Check($"{mode} {operation}, {tags} tags", limit, Run);
            total.Should().BeGreaterThan(0);
        }

        // With ForUpdate the filter always reads the stored bytes first, and the row is read after it. After the first 32
        // rows the other query has only the second read. It saves about 105 bytes per row on 64 bits, 48 of them the text.
        [Theory]
        [InlineData(CompactStorageMode.Legacy)]
        [InlineData(CompactStorageMode.Compact)]
        public void Filter_that_most_rows_match_reads_the_text_it_judges_once(CompactStorageMode mode)
        {
            using var engine = Row.Open(mode, 0);
            using var db = Row.Connect(engine, direct: true);
            var rows = db.GetGeneratedCollection<Row>("rows");
            long Measure(bool twice)
            {
                void Run()
                {
                    var query = rows.Query().Where("CustomerName >= 'customer'");
                    if (twice) query.ForUpdate();
                    if (query.ToEnumerable().Count() != Rows) throw new InvalidOperationException();
                }
                for (var i = 0; i < 4; i++) Run(); // caches, lazy state and tiering
                return Least(Run) / Rows;
            }

            var once = Measure(twice: false);
            var saved = Measure(twice: true) - once;
            _output.WriteLine($"{mode}: {once} B per row, {saved} B saved");
            saved.Should().BeGreaterThan(40);
        }

        // Opening the query costs far more than the document, so compare with a map that can only read documents. Both
        // read one database: the levels of index nodes are random, so in another one a seek visits other nodes.
        [Theory]
        [InlineData(CompactStorageMode.Legacy)] // 808 bytes saved per call on 64 bits
        [InlineData(CompactStorageMode.Compact)] // 368
        public void Find_by_id_builds_no_document(CompactStorageMode mode)
        {
            using var engine = Row.Open(mode, 0);
            long Measure(bool direct)
            {
                using var db = Row.Connect(engine, direct);
                var rows = db.GetGeneratedCollection<Row>("rows");
                var id = new BsonValue(7);
                void Run()
                {
                    for (var i = 0; i < Rounds; i++)
                        if (rows.FindById(id).Id != 7) throw new InvalidOperationException();
                }
                Run(); // caches, lazy state and tiering
                return Least(Run) / Rounds;
            }

            var documents = Measure(direct: false);
            var saved = documents - Measure(direct: true);
            _output.WriteLine($"{mode} by id: {saved} B of {documents} B saved");
            saved.Should().BeGreaterThan(100);
        }

        // An order owns itself, an address with two texts, a list and an array, and for each line an entity and a text.
        // Compact storage gives 1346 B through documents and 442 directly without lines, 6577 and 1408 with 10. A 32-bit
        // process needs less for both, 832 and 280 without lines, so the limit is relative: a third at most is normal.
        [Theory]
        [InlineData(CompactStorageMode.Legacy, 0)]
        [InlineData(CompactStorageMode.Compact, 0)]
        [InlineData(CompactStorageMode.Legacy, 10)]
        [InlineData(CompactStorageMode.Compact, 10)]
        public void Nested_entities_and_items_build_no_documents(CompactStorageMode mode, int lines)
        {
            using var engine = NestedOrder.Open(mode, Rows, lines);
            long Measure(bool direct)
            {
                using var db = NestedOrder.Connect(engine, direct);
                var orders = db.GetGeneratedCollection<NestedOrder>("orders");
                void Run()
                {
                    var count = 0;
                    foreach (var order in orders.FindAll()) count += order.Lines.Count;
                    if (count != Rows * lines) throw new InvalidOperationException();
                }
                for (var i = 0; i < 4; i++) Run(); // caches, lazy state and tiering
                return ThreadAllocation.Measure(() => { for (var i = 0; i < 4; i++) Run(); }) / 4 / Rows;
            }

            var bytes = Measure(direct: true);
            var documents = Measure(direct: false);
            _output.WriteLine($"{mode}, {lines} lines: {documents} B through documents, {bytes} B directly");
            bytes.Should().BeLessThan(documents / 2);
        }

        // Every query makes this state for its rows, also one that finds a single row. The sizes hold for 32 and 64 bits.
        [Fact]
        public void State_of_a_direct_read_is_a_slot_per_field_and_little_else()
        {
            var fields = new MappedFields(Row.Fields);
            MappedValues Create() => new MappedValues(fields);
            Create();
            var bytes = Least(() => { for (var i = 0; i < Rounds; i++) Create(); }) / Rounds;
            var slot = Unsafe.SizeOf<MappedValue>();
            _output.WriteLine($"state: {bytes} B, {slot} B per slot");

            slot.Should().Be(16 + 2 * IntPtr.Size, "a slot holds a reference, 16 bytes of value, its type and a flag");
            (bytes - Row.Fields.Length * slot).Should().BeLessThan(13 * IntPtr.Size, "a slot more for each query is as much as another field");
        }

        [Fact]
        public void Query_through_a_database_costs_one_wrapper_more_than_the_engine()
        {
            using var engine = new LiteEngine();
            engine.Insert("rows", new[] { new BsonDocument { ["_id"] = 1 } }, BsonAutoId.Int32);
            long Measure(ILiteEngine target)
            {
                var query = new LiteDB.Query();
                void Run() { for (var i = 0; i < Rounds; i++) target.Query("rows", query).Dispose(); }
                Run();
                return Least(Run) / Rounds;
            }

            // The wrapper is 24 bytes; it cost 120 with a closure for every query.
            var extra = Measure(new UnboundEngine(engine)) - Measure(engine);
            _output.WriteLine($"wrapper: {extra} B");
            extra.Should().BeInRange(0, 60);
        }

        [Fact]
        public void Query_through_a_transaction_handle_costs_one_wrapper_more_than_the_engine()
        {
            using var engine = new LiteEngine();
            engine.Insert("rows", new[] { new BsonDocument { ["_id"] = 1 } }, BsonAutoId.Int32);
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            using var handle = (LiteTransaction)db.BeginTransaction();
            var query = new LiteDB.Query();
            Func<LiteTransaction, IBsonDataReader> engineQuery = owner => owner.Storage.Query("rows", query);

            long Measure(Func<IBsonDataReader> open)
            {
                void Run() { for (var i = 0; i < Rounds; i++) open().Dispose(); }
                Run();
                return Least(Run) / Rounds;
            }

            // Both run inside one operation of the handle, so only the way into the engine differs.
            var extra = handle.Run(() => Measure(() => handle.Query("rows", query)) - Measure(() => handle.Dispatch(handle, engineQuery)));

            // The wrapper is 32 bytes; it cost 136 with a closure for every query.
            _output.WriteLine($"handle wrapper: {extra} B");
            extra.Should().BeInRange(0, 60);
        }

        // For comparing two amounts: a background collection that other tests start can add kilobytes to one window.
        private static long Least(Action action) => Enumerable.Range(0, 10).Min(_ => ThreadAllocation.Measure(action));

        private void Check(string name, long limit, Action action)
        {
            const int rounds = 4;
            for (var i = 0; i < rounds; i++) action(); // caches, lazy state and tiering
            var bytes = ThreadAllocation.Measure(() => { for (var i = 0; i < rounds; i++) action(); }) / rounds / Rows;
            _output.WriteLine($"{name}: {bytes} B");
            bytes.Should().BeLessThan(limit, name);
        }
    }
}
#endif
