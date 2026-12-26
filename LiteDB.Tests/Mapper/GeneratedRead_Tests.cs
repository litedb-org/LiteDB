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
    /// A generated collection reads its entities from the stored bytes when a query returns whole documents, and
    /// gives the same results as through documents whether it can or not.
    /// </summary>
    public class GeneratedRead_Tests
    {
        private const int Rows = 90;

        internal static LiteDatabase Open(CompactStorageMode mode, bool direct, string filename = ":memory:", bool utcDate = false)
        {
            var db = new LiteDatabase(new ConnectionString { Filename = filename, CompactStorage = mode }, ReadRecord.Mapper(direct));
            db.UtcDate = utcDate;
            return db;
        }

        private static ILiteCollection<ReadRecord> Fill(LiteDatabase db)
        {
            var records = db.GetGeneratedCollection<ReadRecord>("records");
            records.Insert(Enumerable.Range(1, Rows).Select(ReadRecord.Create)).Should().Be(Rows);
            records.EnsureIndex("score", "Score");
            return records;
        }

        private static readonly Dictionary<string, Func<ILiteCollection<ReadRecord>, IEnumerable<ReadRecord>>> Direct =
            new Dictionary<string, Func<ILiteCollection<ReadRecord>, IEnumerable<ReadRecord>>>
            {
                ["all"] = c => c.FindAll(),
                ["by id"] = c => new[] { c.FindById(7) },
                ["missing id"] = c => new[] { c.FindById(7000) }.Where(r => r != null),
                ["index filter"] = c => c.Find("Score = 3"),
                ["stored filter"] = c => c.Find("Name = 'name 3' AND Optional > 5"),
                ["matching filter"] = c => c.Find("_id > 0 AND Ratio >= 0"),
                ["filter with page"] = c => c.Find("Flag = true", 3, 10),
                ["page"] = c => c.Query().Skip(5).Limit(8).ToEnumerable(),
                ["one"] = c => new[] { c.FindOne("Name = 'name 6'") },
                ["index order"] = c => c.Query().OrderBy("Score", Query.Descending).ToList(),
                ["sort"] = c => c.Query().OrderBy("Name").ToArray(),
                ["sort and page"] = c => c.Query().Where("Flag = false").OrderBy("Name").ThenByDescending("_id").Skip(2).Limit(9).ToEnumerable(),
                ["for update"] = c => c.Query().Where("Name = 'name 1'").ForUpdate().ToEnumerable(),
                ["never true"] = c => c.Find("1 = 2")
            };

        // Queries that need documents: the engine must still return them.
        private static readonly Dictionary<string, Func<ILiteCollection<ReadRecord>, IEnumerable<ReadRecord>>> Fallback =
            new Dictionary<string, Func<ILiteCollection<ReadRecord>, IEnumerable<ReadRecord>>>
            {
                ["filter on a computed value"] = c => c.Find("UPPER(Name) = 'NAME 3'"),
                ["sort by a computed value"] = c => c.Query().OrderBy("LENGTH(Name) + Score").ToEnumerable(),
                ["computed filter with sort"] = c => c.Query().Where("ABS(Score) = 3").OrderBy("Name").ToEnumerable()
            };

        public static IEnumerable<object[]> Queries() =>
            from mode in new[] { CompactStorageMode.Legacy, CompactStorageMode.Compact }
            from query in Direct.Keys.Concat(Fallback.Keys)
            select new object[] { mode, query };

        [Theory]
        [MemberData(nameof(Queries))]
        public void Query_returns_the_entities_the_document_path_returns(CompactStorageMode mode, string name)
        {
            var isDirect = Direct.TryGetValue(name, out var query);
            query ??= Fallback[name];
            using var file = new TempFile();
            string[] expected;
            using (var db = Open(mode, false, file.Filename))
            {
                expected = query(Fill(db)).Select(r => r.Describe()).ToArray();
                CompactStorage(db).Should().Be(mode == CompactStorageMode.Compact);
            }

            using var direct = Open(mode, true, file.Filename);
            BorrowedQueryDiagnostics.Reset();
            query(direct.GetGeneratedCollection<ReadRecord>("records")).Select(r => r.Describe()).ToArray().Should().Equal(expected);
            if (isDirect) BorrowedQueryDiagnostics.DocumentsMaterialized.Should().Be(0);
            else BorrowedQueryDiagnostics.DocumentsMaterialized.Should().BeGreaterThan(0);
        }

        internal static bool CompactStorage(LiteDatabase db) =>
            db.Execute("SELECT COUNT(*) FROM $dump WHERE $.pageType = 'Schema'").Single().AsDocument.Values.Single().AsInt32 > 0;

        // Every stored type in every field, including types no writer of this entity stores.
        public static IEnumerable<BsonValue> StoredValues() => new BsonValue[]
        {
            BsonValue.Null, 0, 7, -1, 300, int.MaxValue, 5L, long.MaxValue, long.MinValue, 2.5, double.NaN, double.PositiveInfinity,
            1e300, 3.75m, decimal.MaxValue, "", "text", "Busy", "7", "2.5", "true", "é 世界", true, false,
            new DateTime(2026, 3, 29, 1, 30, 0, DateTimeKind.Utc), DateTime.MinValue, DateTime.MaxValue,
            new Guid(1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11), new ObjectId(1, 2, 3, 4), new byte[0], new byte[] { 1, 2, 3 },
            new BsonArray(), new BsonArray { "a", BsonValue.Null, "" }, new BsonArray { "a", 5, "b" }, new BsonArray { new BsonArray { "x" } },
            new BsonArray { new BsonDocument { ["a"] = 1 }, BsonValue.MinValue, 2.5m, true, new byte[] { 9 } },
            new BsonArray(Enumerable.Range(0, 40).Select(i => new BsonValue("item " + i))),
            new BsonDocument(), new BsonDocument { ["a"] = new BsonArray { 1, new BsonDocument { ["b"] = "c" } } },
            new BsonVector(new[] { 1f, 2f }), BsonValue.MinValue, BsonValue.MaxValue
        };

        [Theory]
        [InlineData(CompactStorageMode.Legacy, false)]
        [InlineData(CompactStorageMode.Legacy, true)]
        [InlineData(CompactStorageMode.Compact, false)]
        [InlineData(CompactStorageMode.Compact, true)]
        public void Every_stored_type_converts_or_fails_like_the_document(CompactStorageMode mode, bool utcDate)
        {
            using var file = new TempFile();
            var ids = new List<int>();
            using (var db = Open(mode, true, file.Filename, utcDate))
            {
                var raw = db.GetCollection("records");
                foreach (var field in ReadRecord.Fields.Skip(1))
                {
                    foreach (var value in StoredValues())
                    {
                        // Another stored order, another case for some names, fields the entity does not have.
                        var document = new BsonDocument { ["_id"] = ids.Count + 1, ["Unmapped"] = value };
                        foreach (var name in ReadRecord.Fields.Skip(1).Reverse())
                            document[ids.Count % 3 == 0 ? name.ToLowerInvariant() : name] = name == field ? value : ReadRecord.Serialize(ReadRecord.Create(1), default)[name];
                        document["AlsoUnmapped"] = new BsonDocument { ["Name"] = "not this one" };
                        raw.Insert(document);
                        ids.Add(ids.Count + 1);
                    }
                }
                raw.Insert(new BsonDocument { ["_id"] = ids.Count + 1 });
                ids.Add(ids.Count + 1);
                CompactStorage(db).Should().Be(mode == CompactStorageMode.Compact);
            }

            int failed = 0, read = 0;
            var direct = Outcomes(true);
            var documents = Outcomes(false);
            direct.Should().Equal(documents);
            failed.Should().BeGreaterThan(100);
            read.Should().BeGreaterThan(100);

            string[] Outcomes(bool isDirect)
            {
                using var db = Open(mode, isDirect, file.Filename, utcDate);
                var records = db.GetGeneratedCollection<ReadRecord>("records");
                return ids.Select(id =>
                {
                    try
                    {
                        var text = records.FindById(id).Describe();
                        read++;
                        return text;
                    }
                    catch (Exception ex)
                    {
                        failed++;
                        return id + " " + ex.GetType().FullName + ": " + ex.Message;
                    }
                }).ToArray();
            }
        }

        [Theory]
        [InlineData(true, true)]
        [InlineData(true, false)]
        [InlineData(false, true)]
        [InlineData(false, false)]
        public void Mapper_settings_read_back_the_same_entities(bool enumAsInteger, bool serializeNulls)
        {
            string[] Read(bool direct)
            {
                var mapper = ReadRecord.Mapper(direct);
                mapper.EnumAsInteger = enumAsInteger;
                mapper.SerializeNullValues = serializeNulls;
                using var db = new LiteDatabase(new MemoryStream(), mapper);
                return Fill(db).FindAll().Select(r => r.Describe()).ToArray();
            }

            Read(true).Should().Equal(Read(false)).And.HaveCount(Rows);
        }

        [Fact]
        public void Read_transform_receives_documents()
        {
            var settings = new EngineSettings { DataStream = new MemoryStream() };
            var seen = new List<BsonValue>();
            settings.ReadTransform = (collection, value) =>
            {
                seen.Add(value);
                if (value is BsonDocument document && document.ContainsKey("Name")) document["Name"] = "transformed";
                return value;
            };
            using var db = new LiteDatabase(new LiteEngine(settings), ReadRecord.Mapper(true));
            var records = Fill(db);

            records.FindAll().Should().OnlyContain(r => r.Name == "transformed");
            records.FindById(3).Name.Should().Be("transformed");
            seen.Should().HaveCount(Rows + 1).And.OnlyContain(v => v.AsDocument.Count > 10);
        }

        [Fact]
        public void Read_transform_set_during_a_query_never_sees_a_row_without_fields()
        {
            var settings = new EngineSettings { DataStream = new MemoryStream() };
            using var db = new LiteDatabase(new LiteEngine(settings), ReadRecord.Mapper(true));
            var records = Fill(db);
            var second = records.FindById(2).Describe();

            using var rows = records.FindAll().GetEnumerator();
            rows.MoveNext().Should().BeTrue();
            settings.ReadTransform = (collection, value) => throw new InvalidOperationException("no document to transform");
            rows.MoveNext().Should().BeTrue();
            rows.Current.Describe().Should().Be(second);
            records.Invoking(c => c.FindById(1)).Should().Throw<InvalidOperationException>("later queries use the transform");
        }

        [Fact]
        public void Other_engines_see_ordinary_queries()
        {
            // An engine derived from LiteDB's own can replace its queries too.
            foreach (var engine in new ILiteEngine[] { new DerivedEngine(), new ForwardingEngine(new LiteEngine(new MemoryStreamSettings())) })
            {
                using var db = new LiteDatabase(engine, ReadRecord.Mapper(true));
                var records = Fill(db);
                BorrowedQueryDiagnostics.Reset();
                records.FindAll().ToList().Should().HaveCount(Rows).And.OnlyContain(r => r.Name != null);
                records.FindById(3).Id.Should().Be(3);
                BorrowedQueryDiagnostics.DocumentsMaterialized.Should().Be(Rows + 1);
                ((ICountQueries)engine).Queries.Should().Be(2);
            }
        }

        [Fact]
        public void Same_query_can_return_entities_and_documents_in_any_order()
        {
            using var db = Open(CompactStorageMode.Compact, true);
            var records = Fill(db);
            var query = (LiteQueryable<ReadRecord>)records.Query().Where("Score = 3");
            var expected = query.ToList().Select(r => r.Describe()).ToArray();
            expected.Should().NotBeEmpty();

            void Documents()
            {
                query.ToDocuments().Should().HaveCount(expected.Length).And.OnlyContain(d => d["Score"] == 3 && d.Count > 10);
                using var reader = query.ExecuteReader();
                reader.Read().Should().BeTrue();
                reader["Score"].AsInt32.Should().Be(3);
            }

            Documents();
            query.ToEnumerable().Select(r => r.Describe()).Should().Equal(expected);
            Documents();
            query.GetPlan()["lookup"]["loader"].AsString.Should().Be("document");
            query.ToArray().Select(r => r.Describe()).Should().Equal(expected);
            query.Count().Should().Be(expected.Length);
            query.Exists().Should().BeTrue();

            // The caller's own Query object must carry nothing over to another collection.
            var own = new Query();
            own.Where.Add("Score = 3");
            records.Find(own).Select(r => r.Describe()).Should().Equal(expected);
            db.GetCollection("records").Find(own).Should().HaveCount(expected.Length).And.OnlyContain(d => d.Count > 10);
            records.Find(own).Select(r => r.Describe()).Should().Equal(expected);

            query.Into("copies", BsonAutoId.Int32).Should().Be(expected.Length);
            db.GetGeneratedCollection<ReadRecord>("copies").FindAll().Select(r => r.Describe()).Should().BeEquivalentTo(expected);
        }

        [Fact]
        public void Grouping_and_projection_use_documents()
        {
            using var db = Open(CompactStorageMode.Compact, true);
            var records = Fill(db);
            records.Query().Select("{ Name, Score }").ToList().Should().HaveCount(Rows).And.OnlyContain(d => d.Count == 2);
            records.Query().Select("$").ToList().Should().HaveCount(Rows).And.OnlyContain(d => d.Count > 10);
            records.Query().GroupBy("Score").Select("{ score: @key, count: COUNT(*) }").ToList().Should().HaveCount(10);
            records.Query().Select("COUNT(*._id)").ToList().Single().Values.Single().AsInt32.Should().Be(Rows);
        }
    }
}
