using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Xunit;

namespace LiteDB.Tests.Mapper
{
    public partial class GeneratedLinqCache_Tests
    {
        [Fact]
        public void Repeated_queries_share_a_template_and_read_captured_values_on_every_call()
        {
            var mapper = Mapper();
            var templates = new List<object>();
            foreach (var value in new[] { 3, 7, 3 }) // A, B, A
            {
                var expression = Generated(mapper, Score(value));
                expression.Parameters["p0"].AsInt32.Should().Be(value);
                expression.ExecuteScalar(new BsonDocument { ["Score"] = value }).AsBoolean.Should().BeTrue();
                expression.Parameters["p0"] = 999; // a caller owns its own parameters and fields
                expression.Fields.Clear();
                templates.Add(expression.Expression);
            }
            templates.Distinct().Should().ContainSingle();
            Generated(mapper, Score(1)).Fields.Should().Equal("Score");
            mapper.GeneratedLinqExpressionCacheCount.Should().Be(1);
        }

        [Fact]
        public void A_mapper_without_generated_queries_creates_no_cache()
        {
            var mapper = Mapper();
            mapper.GetExpression(Score(1));
            mapper.GeneratedLinqExpressionCacheCount.Should().Be(0);
            typeof(BsonMapper).GetField("_generatedLinqExpressionCache", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
                .GetValue(mapper).Should().BeNull();
        }

        [Fact]
        public void Captured_values_convert_alike_on_first_and_later_calls()
        {
            object captured = null;
            Expression<Func<Row, object>> query = x => captured;
            var values = new object[]
            {
                1, null, " spaced ", "", "text", 2L, 3.5d, 4.5m, 5.5f, true, 'c', (byte)6, (sbyte)-7, (short)-8, (ushort)9, 10u, ulong.MaxValue,
                State.Ready, Guid.NewGuid(), ObjectId.NewObjectId(), new byte[] { 1, 2 },
                new DateTime(2024, 3, 31, 1, 30, 0, DateTimeKind.Local), new DateTime(2024, 3, 31, 1, 30, 0, DateTimeKind.Utc),
                new DateTimeOffset(2024, 3, 31, 1, 30, 0, TimeSpan.FromHours(3)), TimeSpan.FromMinutes(5), new Uri("https://localhost/"),
                new[] { 1, 2 }, new List<string> { " a ", "" }, new Dictionary<string, object> { ["k"] = " v " },
                new BsonValue("bson "), new BsonArray(1, 2), new BsonDocument { ["a"] = 1 }, 1
            };
            foreach (var trim in new[] { true, false })
            foreach (var emptyToNull in new[] { true, false })
            {
                var mapper = Mapper();
                mapper.TrimWhitespace = trim;
                mapper.EmptyStringToNull = emptyToNull;
                foreach (var value in values)
                {
                    captured = value;
                    var actual = Generated(mapper, query).Parameters["p0"];
                    actual.Should().Be(Direct(mapper, query).Parameters["p0"], "of {0}", value);
                    actual.Type.Should().Be(Direct(mapper, query).Parameters["p0"].Type);
                    if (value is string text) actual.AsString.Should().Be(text);
                }
                mapper.GeneratedLinqExpressionCacheCount.Should().Be(1);
            }
        }

        [Fact]
        public void Mapper_settings_apply_to_cached_queries()
        {
            var mapper = Mapper();
            var states = new[] { State.Ready };
            var names = new[] { " a ", "" };
            Expression<Func<Row, bool>> byState = x => states.Contains(x.State);
            Expression<Func<Row, bool>> byName = x => names.Contains(x.Name);
            for (var round = 0; round < 3; round++)
            {
                mapper.EnumAsInteger = !mapper.EnumAsInteger;
                mapper.TrimWhitespace = !mapper.TrimWhitespace;
                mapper.EmptyStringToNull = !mapper.EmptyStringToNull;
                foreach (var query in new[] { byState, byName })
                {
                    var actual = Generated(mapper, query);
                    var expected = Direct(mapper, query);
                    actual.Source.Should().Be(expected.Source);
                    actual.Parameters.ToString().Should().Be(expected.Parameters.ToString());
                }
            }
        }

        [Fact]
        public void Captured_application_objects_are_refused_after_cached_native_values()
        {
            var mapper = Mapper();
            object captured = 12;
            Expression<Func<Row, object>> query = x => captured;
            Generated(mapper, query).Parameters["p0"].AsInt32.Should().Be(12);

            foreach (var refused in new object[] { new Unmapped { Number = 42 }, new[] { new Unmapped() }, new Dictionary<int, int> { [1] = 1 } })
            {
                captured = refused;
                Failure(() => Generated(mapper, query)).Should().BeOfType<NotSupportedException>()
                    .Which.Message.Should().Be(Failure(() => Direct(mapper, query)).Message);
                captured = 21;
                Generated(mapper, query).Parameters["p0"].AsInt32.Should().Be(21);
            }
            mapper.GeneratedLinqExpressionCacheCount.Should().Be(1);
        }

        [Fact]
        public void Captured_generated_entities_use_their_generated_map_on_every_call()
        {
            var mapper = Mapper();
            var calls = 0;
            mapper.RegisterGeneratedExecutionMap(new GeneratedEntityMap<Row>(
                (row, options) => new BsonDocument { ["generated"] = row.Score + ++calls }, (document, options) => new Row()));
            var captured = new Row { Score = 10 };
            Expression<Func<Row, object>> query = x => captured;
            Generated(mapper, query).Parameters["p0"]["generated"].AsInt32.Should().Be(11);
            captured = new Row { Score = 20 };
            Generated(mapper, query).Parameters["p0"]["generated"].AsInt32.Should().Be(22);
        }

        [Fact]
        public void Failures_keep_their_type_and_text_on_cached_queries()
        {
            var mapper = Mapper();
            Exception failure = null;
            mapper.RegisterType<Uri>(uri => failure == null ? uri.ToString() : throw failure, value => new Uri(value.AsString));
            object captured = new Uri("https://localhost/");
            var source = new Source();
            Expression<Func<Row, object>> converted = x => captured;
            Expression<Func<Row, bool>> getter = x => x.Score == source.Value;
            Expression<Func<Row, bool>> method = x => x.Score == source.Values.First();
            Generated(mapper, converted);
            Generated(mapper, getter);
            Generated(mapper, method);
            Generated(mapper, method);
            mapper.GeneratedLinqExpressionCacheCount.Should().Be(3);

            foreach (var error in new Exception[] { new InvalidOperationException("converter"), new NotSupportedException("converter"), new FormatException("converter") })
            {
                failure = source.Failure = error;
                foreach (var query in new LambdaExpression[] { converted, getter, method })
                {
                    // A value read from a captured object fails only when a document needs it, a converter fails at once.
                    var deferred = !ReferenceEquals(query, converted);
                    (Failure(() => mapper.GetGeneratedExpression(query, false)) == null).Should().Be(deferred);
                    (Failure(() => Direct(mapper, query)) == null).Should().Be(deferred);
                    var row = new BsonDocument { ["Score"] = 5 };
                    var actual = Failure(() => mapper.GetGeneratedExpression(query, false).ExecuteScalar(row));
                    var expected = Failure(() => Direct(mapper, query).ExecuteScalar(row));
                    actual.Should().NotBeNull();
                    actual.Message.Should().Contain(error.Message);
                    actual.GetType().Should().Be(expected.GetType());
                    actual.Message.Should().Be(expected.Message);
                }
            }
            failure = source.Failure = null;
            Generated(mapper, getter).Parameters["p0"].AsInt32.Should().Be(5);
        }

        [Fact]
        public void Unregistered_members_are_refused_on_every_call()
        {
            var mapper = Mapper();
            Expression<Func<Row, bool>> nested = x => x.Other.Number == 1;
            Expression<Func<Unmapped, bool>> root = x => x.Number == 1;
            mapper.GetExpression(nested); // runtime mapping knows both types afterwards; generated mapping must not
            mapper.GetExpression(root);
            for (var i = 0; i < 3; i++)
            {
                Failure(() => Generated(mapper, nested)).Should().BeOfType<InvalidOperationException>();
                Failure(() => Generated(mapper, root)).Should().BeOfType<InvalidOperationException>();
            }
            mapper.GeneratedLinqExpressionCacheCount.Should().Be(0);

            mapper.RegisterGeneratedEntityMapper(new BsonMapper().GetEntityMapper(typeof(Unmapped)));
            Generated(mapper, nested).Source.Should().Contain("$.Other.Number");
        }

        [Fact]
        public void Mappers_and_mapping_modes_never_share_a_translation()
        {
            var first = Mapper("one");
            var second = Mapper("two");
            for (var i = 0; i < 3; i++)
            {
                Generated(first, Score(i)).Source.Should().Contain("$.one");
                Generated(second, Score(i)).Source.Should().Contain("$.two");
                first.GetExpression(Score(i)).Source.Should().Contain("$.Score");
            }
        }

        [Fact]
        public void Changed_generated_member_metadata_is_never_served_from_the_cache()
        {
            var mapper = Mapper();
            Generated(mapper, Score(1)).Source.Should().Contain("$.Score");
            var members = mapper.GetGeneratedEntityMapper(typeof(Row)).Members;
            var member = members.Single(x => x.MemberName == nameof(Row.Score));
            member.FieldName = "changed";
            Generated(mapper, Score(2)).Source.Should().Contain("$.changed");
            members.Remove(member);
            Failure(() => Generated(mapper, Score(3))).Should().BeOfType<NotSupportedException>();
        }

        [Fact]
        public void Abstract_ids_are_cached_under_the_field_the_generated_map_names()
        {
            var mapper = new BsonMapper();
            mapper.RegisterGeneratedEntityMapper(new BsonMapper().GetEntityMapper(typeof(Keyed)));
            Expression<Func<Keyed, bool>> query = x => x.Id == 1;
            var expected = Direct(mapper, query).Source;
            for (var i = 0; i < 3; i++) Generated(mapper, query).Source.Should().Be(expected);
            // Runtime mapping of a concrete type changes how runtime queries read the abstract id, and only those.
            mapper.GetEntityMapper(typeof(KeyedRow));
            mapper.GetExpression(query).Source.Should().NotBe(expected);
            for (var i = 0; i < 3; i++) Generated(mapper, query).Source.Should().Be(expected);
            mapper.GeneratedLinqExpressionCacheCount.Should().Be(1);
        }

        [Fact]
        public void Values_that_choose_the_translation_are_not_frozen()
        {
            var mapper = Mapper();
            var index = 0;
            var mode = StringComparison.Ordinal;
            var state = State.New;
            Expression<Func<Row, bool>> byIndex = x => x.Values[index] == 1;
            Expression<Func<Row, bool>> byMode = x => x.Name.Equals("ready", mode);
            Expression<Func<Row, bool>> byState = x => x.State == state;
            for (var i = 0; i < 4; i++)
            {
                foreach (var query in new[] { byIndex, byMode, byState })
                {
                    var actual = Generated(mapper, query);
                    var expected = Direct(mapper, query);
                    actual.Source.Should().Be(expected.Source);
                    actual.Parameters.ToString().Should().Be(expected.Parameters.ToString());
                }
                index++;
                state = state == State.New ? State.Ready : State.New;
                mode = mode == StringComparison.Ordinal ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            }
        }

        [Fact]
        public void Concurrent_queries_keep_their_own_values()
        {
            for (var round = 0; round < 20; round++)
            {
                var mapper = Mapper();
                Parallel.For(0, 200, i =>
                {
                    var expression = Generated(mapper, Score(i));
                    if (i % 3 == 0) Thread.Yield();
                    expression.Parameters["p0"].AsInt32.Should().Be(i);
                    expression.ExecuteScalar(new BsonDocument { ["Score"] = i }).AsBoolean.Should().BeTrue();
                });
                mapper.GeneratedLinqExpressionCacheCount.Should().Be(1);
            }
        }

        [Fact]
        public void The_cache_keeps_no_captured_object_alive()
        {
            var mapper = Mapper();
            var captured = new[] { Capture(mapper, 1), Capture(mapper, 2), Capture(mapper, 3) };
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            captured.Any(x => x.IsAlive).Should().BeFalse();
            mapper.GeneratedLinqExpressionCacheCount.Should().Be(2);
            GC.KeepAlive(mapper);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static WeakReference Capture(BsonMapper mapper, int value)
        {
            var source = new Source { Values = { [0] = value } };
            Expression<Func<Row, bool>> plain = x => x.Score == source.Value;
            Expression<Func<Row, bool>> compiled = x => x.Score == source.Values.First();
            Generated(mapper, plain);
            Generated(mapper, compiled);
            return new WeakReference(source);
        }

        private static BsonMapper Mapper(string score = nameof(Row.Score))
        {
            var entity = new BsonMapper().GetEntityMapper(typeof(Row));
            entity.Members.Single(x => x.MemberName == nameof(Row.Score)).FieldName = score;
            var mapper = new BsonMapper();
            mapper.RegisterGeneratedEntityMapper(entity);
            return mapper;
        }

        private static BsonExpression Generated<T, K>(BsonMapper mapper, Expression<Func<T, K>> query) => mapper.GetGeneratedExpression(query);

        private static BsonExpression Direct(BsonMapper mapper, LambdaExpression query) =>
            new LinqExpressionTranslator(mapper, query, useGeneratedMappers: true).Resolve(query.ReturnType == typeof(bool));

        private static Exception Failure(Action action)
        {
            try { action(); }
            catch (Exception exception) { return exception; }
            return null;
        }

        private static Expression<Func<Row, bool>> Score(int value) => x => x.Score == value;

        private class Source
        {
            internal Exception Failure;
            private readonly List<int> _values = new List<int> { 5 };
            public int Value => Failure == null ? 5 : throw Failure;
            public List<int> Values => Failure == null ? _values : throw Failure;
        }

        public enum State { New, Ready }

        public class Row
        {
            public int Id { get; set; }
            public int Score { get; set; }
            public string Name { get; set; }
            public State State { get; set; }
            public int[] Values { get; set; }
            public Unmapped Other { get; set; }
        }

        public class Unmapped
        {
            public int Number { get; set; }
        }

        public abstract class Keyed
        {
            public abstract int Id { get; set; }
        }

        public class KeyedRow : Keyed
        {
            [BsonId]
            public int Key { get; set; }
            public override int Id { get; set; }
        }
    }
}
