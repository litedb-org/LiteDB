#if NET8_0_OR_GREATER
using System;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Text;
using FluentAssertions;
using Xunit;

namespace LiteDB.Tests.Mapper
{
    /// <summary>
    /// The LINQ caches live as long as their mapper, and must not keep a plugin's assembly loaded for that long.
    /// </summary>
    public class LinqCacheUnloading_Tests
    {
        [Theory]
        [InlineData(true, nameof(Plugin.Field))]
        [InlineData(false, nameof(Plugin.Field))]
        [InlineData(true, nameof(Plugin.GenericArgument))]
        [InlineData(false, nameof(Plugin.GenericArgument))]
        [InlineData(true, nameof(Plugin.StaticField))]
        [InlineData(false, nameof(Plugin.StaticField))]
        [InlineData(true, nameof(Plugin.EnumValue))]
        [InlineData(false, nameof(Plugin.EnumValue))]
        [InlineData(true, nameof(Plugin.NotReusable))]
        [InlineData(false, nameof(Plugin.NotReusable))]
#if NET10_0_OR_GREATER // .NET 8 itself keeps the assembly loaded once this member is read, without LiteDB as well
        [InlineData(true, nameof(Plugin.InheritedStaticMember))]
        [InlineData(false, nameof(Plugin.InheritedStaticMember))]
#endif
        public void Queries_of_a_plugin_do_not_keep_its_assembly_loaded(bool generated, string query)
        {
            using var db = new LiteDatabase(":memory:", Mapper());
            var rows = generated ? db.GetGeneratedCollection<Row>("rows") : db.GetCollection<Row>("rows");
            rows.Insert(new[] { new Row { Id = 1, Score = 5, Name = "Ada" }, new Row { Id = 2, Score = 6, Name = "Alan" } });

            var context = QueryAndUnload(rows, query);
            Cached(db.Mapper, generated).Should().Be(0);
            for (var i = 0; i < 50 && context.IsAlive; i++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }

            context.IsAlive.Should().BeFalse();
            // The mapper and its caches are still in use, and still cache the application's own queries.
            var score = 5;
            for (var i = 0; i < 2; i++) rows.Find(x => x.Score == score).Single().Name.Should().Be("Ada");
            Cached(db.Mapper, generated).Should().Be(1);
        }

        // .NET's expression interpreter itself keeps an assembly loaded once a captured value calls a method of it, or
        // one with a generic argument of it. The caches must not add to that, which only their count can show.
        [Theory]
        [InlineData(true, nameof(Plugin.GenericMethodArgument))]
        [InlineData(false, nameof(Plugin.GenericMethodArgument))]
        [InlineData(true, nameof(Plugin.InheritedStaticMember))]
        [InlineData(false, nameof(Plugin.InheritedStaticMember))]
        public void A_member_that_names_a_plugin_only_indirectly_is_not_cached(bool generated, string query)
        {
            using var db = new LiteDatabase(":memory:", Mapper());
            var rows = generated ? db.GetGeneratedCollection<Row>("rows") : db.GetCollection<Row>("rows");
            rows.Insert(new Row { Id = 1, Score = 5, Name = "Ada" });

            QueryAndUnload(rows, query);
            Cached(db.Mapper, generated).Should().Be(0);
        }

        private static int Cached(BsonMapper mapper, bool generated) =>
            generated ? mapper.GeneratedLinqExpressionCacheCount : mapper.LinqExpressionCacheCount;

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static WeakReference QueryAndUnload(ILiteCollection<Row> rows, string query)
        {
            // A second copy of this assembly is the plugin. LiteDB and the row type stay the application's.
            var context = new AssemblyLoadContext("linq-cache-plugin", isCollectible: true);
            var plugin = context.LoadFromAssemblyPath(typeof(Plugin).Assembly.Location).GetType(typeof(Plugin).FullName, true);
            plugin.Assembly.Should().NotBeSameAs(typeof(Plugin).Assembly);
            var build = plugin.GetMethod(query, BindingFlags.Static | BindingFlags.NonPublic);
            for (var i = 0; i < 3; i++)
            {
                var predicate = (Expression<Func<Row, bool>>)build.Invoke(null, new object[] { Expression.Parameter(typeof(Row), "x") });
                rows.Find(predicate).Single().Name.Should().Be("Ada");
            }
            context.Unload();
            return new WeakReference(context);
        }

        private static BsonMapper Mapper()
        {
            var mapper = new BsonMapper();
            mapper.RegisterGeneratedEntityMapper(new BsonMapper().GetEntityMapper(typeof(Row)));
            mapper.RegisterGeneratedExecutionMap(new GeneratedEntityMap<Row>(
                (row, options) => new BsonDocument { ["_id"] = row.Id, ["Score"] = row.Score, ["Name"] = row.Name },
                (document, options) => new Row { Id = document["_id"], Score = document["Score"], Name = document["Name"] }));
            return mapper;
        }

        public sealed class Row
        {
            public int Id { get; set; }
            public int Score { get; set; }
            public string Name { get; set; }
        }

        /// <summary>
        /// Runs from the unloadable copy, where the captured object is of the plugin's own type.
        /// </summary>
        private static class Plugin
        {
            private sealed class Settings
            {
                internal int Score = 5;
                internal string Name = "Ada";
            }

            internal static LambdaExpression Field(ParameterExpression row)
            {
                var settings = new Settings();
                return Equal(row, "Score", () => settings.Score);
            }

            // Only the generic argument of a framework type names the plugin's assembly.
            internal static LambdaExpression GenericArgument(ParameterExpression row) =>
                Expression.Lambda(Expression.Equal(Expression.Property(row, "Score"),
                    Expression.Property(Expression.Constant(new Settings[5].ToList()), "Count")), row);

            private enum Level { High = 5 }

            // No member is of the plugin, only a node's type is.
            internal static LambdaExpression EnumValue(ParameterExpression row) =>
                Expression.Lambda(Expression.Equal(Expression.Property(row, "Score"),
                    Expression.Convert(Expression.Constant(Level.High), typeof(int))), row);

            private static readonly int Five = 5;

            // No node has a type of the plugin, only the member does.
            internal static LambdaExpression StaticField(ParameterExpression row) => Equal(row, "Score", () => Five);

            // Neither a node's type nor the method's own type is of the plugin.
            internal static LambdaExpression GenericMethodArgument(ParameterExpression row) => Equal(row, "Score", () => Unsafe.SizeOf<FiveBytes>());

            private sealed class DerivedEncoding : UTF8Encoding { }

            // Encoding.UTF8, looked up through a type of the plugin. Its declaring type is the framework's.
            internal static LambdaExpression InheritedStaticMember(ParameterExpression row)
            {
                var utf8 = typeof(DerivedEncoding).GetProperty("UTF8", BindingFlags.Public | BindingFlags.Static | BindingFlags.FlattenHierarchy);
                var fiveLetters = Expression.Property(Expression.Property(null, utf8), "WebName");
                return Expression.Lambda(Expression.Equal(Expression.Property(row, "Score"), Expression.Property(fiveLetters, "Length")), row);
            }

            [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential, Size = 5)]
            private struct FiveBytes { }

            internal static LambdaExpression NotReusable(ParameterExpression row)
            {
                var settings = new Settings();
                Expression<Func<string>> name = () => settings.Name;
                var equals = typeof(string).GetMethod(nameof(string.Equals), new[] { typeof(string), typeof(StringComparison) });
                return Expression.Lambda(Expression.Call(Expression.Property(row, "Name"), equals, name.Body,
                    Expression.Constant(StringComparison.Ordinal)), row);
            }

            private static LambdaExpression Equal<T>(ParameterExpression row, string member, Expression<Func<T>> value) =>
                Expression.Lambda(Expression.Equal(Expression.Property(row, member), value.Body), row);
        }
    }
}
#endif
