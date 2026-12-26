using System;
using System.Linq;
using System.Reflection;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Issues
{
    // Indexes that an earlier version stored, or that were created on the other form.
    public partial class Issue3192_Tests
    {
        /// <summary>
        /// An earlier version could compute the keys with one form and store the text of both. The cache is given the
        /// function of the other form to write such an index.
        /// </summary>
        [Fact]
        public void A_rebuild_repairs_keys_that_an_earlier_version_computed_with_the_other_form()
        {
            var (implicitText, explicitText) = Pair("({0} ALL > 1 AND _id < {1})");
            var cache = (CompiledExpressionCache)typeof(BsonExpression)
                .GetField("_compiledCache", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
            var stored = BsonExpression.Create(implicitText).Source;
            // Compiled apart, or its inner parts would find the planted function under their own text and call themselves.
            var function = WithoutCache(() => BsonExpression.Create(implicitText));
            cache.Add<BsonExpressionScalarDelegate>(stored, (source, root, current, collation, parameters) =>
                function.ExecuteScalar(source, root, current, collation, parameters));
            using var file = new TempFile();
            using (var db = new LiteDatabase(file.Filename))
            {
                db.GetCollection("rows").InsertBulk(Documents());
                db.GetCollection("rows").EnsureIndex("old", stored);
            }

            WithoutCache(() =>
            {
                using var db = new LiteDatabase(file.Filename);
                var rows = db.GetCollection("rows");
                int[] Find(string text) => rows.Find(text + " IN [true]").Select(x => x["_id"].AsInt32).ToArray();
                var expected = Ids(x => Explicit(x).All(GreaterThanOne));

                Find(explicitText).Should().NotBeEquivalentTo(expected, "the index holds the keys of the other form");
                Find(implicitText).Should().BeEquivalentTo(Ids(x => Implicit(x).All(GreaterThanOne)), "it does not use that index");
                db.Rebuild();
                Find(explicitText).Should().BeEquivalentTo(expected);
                IndexOf(rows.Query().Where(explicitText + " IN [true]")).Should().Be("old");

                // Dropping it is how the implicit form gets its index back.
                rows.DropIndex("old").Should().BeTrue();
                rows.EnsureIndex("old", implicitText).Should().BeTrue();
                IndexOf(rows.Query().Where(implicitText + " IN [true]")).Should().Be("old");
                return true;
            }).Should().BeTrue();
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void An_index_stored_by_an_earlier_version_stays_as_it_is(bool readOnly)
        {
            // Earlier versions stored the shared Source, which parses to the [*] form.
            const string stored = "($.Tags[*] ALL>1)";
            using var file = new TempFile();
            using (var db = new LiteDatabase(file.Filename))
            {
                db.GetCollection("rows").InsertBulk(Documents());
                db.GetCollection("rows").EnsureIndex("old", stored);
            }

            using (var db = new LiteDatabase(new ConnectionString { Filename = file.Filename, ReadOnly = readOnly }))
            {
                var rows = db.GetCollection("rows");
                rows.EnsureIndex("old", "($.Tags ALL > 1)").Should().BeFalse("applications ensure their indexes at every start");
                rows.EnsureIndex("($.Tags ALL > 1)").Should().BeFalse();
                rows.EnsureIndex("old", stored).Should().BeFalse();
                Action other = () => rows.EnsureIndex("old", "($.Tags ALL > 2)");
                other.Should().Throw<LiteException>().Which.ErrorCode.Should().Be(LiteException.INDEX_ALREADY_EXIST);

                db.Execute("SELECT expression FROM $indexes WHERE name = 'old'").ToEnumerable().Single()["expression"].AsString.Should().Be(stored);
                AssertKeys(rows, "old", stored, x => Explicit(x).All(GreaterThanOne));
                rows.Find("($.Tags ALL > 1) IN [true]").Select(x => x["_id"].AsInt32)
                    .Should().BeEquivalentTo(Ids(x => Implicit(x).All(GreaterThanOne)));
            }
        }

        [Fact]
        public void Ensuring_the_other_form_reports_only_a_guarantee_that_holds()
        {
            const string implicitText = "COUNT(MAP($.Tags => @))";
            const string explicitText = "COUNT(MAP($.Tags[*] => @))";
            foreach (var isUnique in new[] { false, true })
            {
                using var db = new LiteDatabase(":memory:");
                var rows = db.GetCollection("rows");
                rows.EnsureIndex(implicitText, isUnique).Should().BeTrue();
                rows.EnsureIndex(implicitText, isUnique).Should().BeFalse();
                rows.EnsureIndex("custom", "COUNT(MAP($.Other => @))", isUnique).Should().BeTrue();
                rows.EnsureIndex("COUNT(MAP($.Other[*] => @))").Should().BeFalse();

                // An application that ensures both forms goes on, as it did when they were one.
                rows.EnsureIndex(explicitText).Should().BeFalse();
                rows.EnsureIndex("COUNTMAPTags", explicitText).Should().BeFalse();
                foreach (var unique in new Action[]
                {
                    () => rows.EnsureIndex(explicitText, true),
                    () => rows.EnsureIndex("COUNTMAPTags", explicitText, true)
                })
                    unique.Should().Throw<LiteException>().Which.ErrorCode.Should().Be(LiteException.INDEX_ALREADY_EXIST);
                Action same = () => rows.EnsureIndex(implicitText, true);
                if (isUnique) same.Should().NotThrow();
                else same.Should().Throw<LiteException>().Which.ErrorCode.Should().Be(LiteException.INDEX_ALREADY_EXIST);
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_unique_index_with_the_earlier_text_is_still_ensured(bool readOnly)
        {
            using var file = new TempFile();
            using (var db = new LiteDatabase(file.Filename))
            {
                var rows = db.GetCollection("rows");
                rows.Insert(new BsonDocument { ["_id"] = 1, ["v"] = new BsonArray { 1, 2 } });
                rows.EnsureIndex("old", "COUNT(MAP($.Tags[*] => @))", true).Should().BeTrue();
                rows.EnsureIndex("exact", "COUNT(MAP($.Other => @))", true).Should().BeTrue();
            }

            using (var db = new LiteDatabase(new ConnectionString { Filename = file.Filename, ReadOnly = readOnly }))
            {
                var rows = db.GetCollection("rows");
                rows.EnsureIndex("old", "COUNT(MAP($.Tags => @))", true).Should().BeFalse();
                Action other = () => rows.EnsureIndex("exact", "COUNT(MAP($.Other[*] => @))", true);
                other.Should().Throw<LiteException>().Which.ErrorCode.Should().Be(LiteException.INDEX_ALREADY_EXIST);
            }
        }

        [Theory]
        [InlineData(null)]
        [InlineData("$.a")]
        [InlineData("FOO((")]
        public void An_index_text_that_says_nothing_is_no_index_on_the_expression(string stored)
        {
            foreach (var unique in new[] { false, true })
                IndexExpressionIdentity.WasStoredFor(stored, BsonExpression.Create("COUNT(MAP($.a => @))"), unique).Should().BeFalse();
        }

        [Fact]
        public void An_index_on_a_text_that_ends_in_a_comment_is_no_index_on_the_field()
        {
            using var db = new LiteDatabase(":memory:");
            var rows = db.GetCollection("rows");
            rows.Insert(new BsonDocument { ["_id"] = 1, ["a"] = 5 });
            // An earlier version stored the text of `$.a - -1` without the space.
            var minus = BsonExpression.Create("$.a - -1");
            minus.ExactSource = null;
            rows.EnsureIndex("a1", minus).Should().BeTrue();
            db.Execute("SELECT expression FROM $indexes WHERE name = 'a1'").ToEnumerable().Single()["expression"].AsString.Should().Be("$.a--1");

            rows.EnsureIndex("$.a").Should().BeTrue();
            IndexOf(rows.Query().Where("$.a = 5")).Should().Be("a");
        }
    }
}
