using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Xunit;

namespace LiteDB.Tests.Expressions
{
    /// <summary>
    /// A comparison is compiled when it is first executed, and a literal never is.
    /// </summary>
    public class ExpressionDeferral_Tests
    {
        public static IEnumerable<object[]> Operators() =>
            from quantifier in new[] { "", "ANY ", "ALL " }
            from operation in ExpressionTextGenerator.Comparisons
            select new object[] { quantifier + operation };

        [Theory]
        [MemberData(nameof(Operators))]
        public void Comparison_compiles_once_on_its_first_execution(string operation)
        {
            EmptyCache();
            var field = "f" + Guid.NewGuid().ToString("N");
            var left = operation.StartsWith("A") ? field + "[*]" : field;
            var right = operation.EndsWith("BETWEEN") ? "1 AND 2" : "1";
            BsonExpression.Create(left);

            BsonExpression expression = null;
            Compilations(() => expression = BsonExpression.Create($"{left} {operation} {right}")).Should().Be(0);
            var document = new BsonDocument { [field] = operation.StartsWith("A") ? new BsonArray(1) : (BsonValue)1 };

            Compilations(() => expression.ExecuteScalar(document)).Should().Be(1);
            Compilations(() => expression.ExecuteScalar(document)).Should().Be(0);
            Compilations(() => expression.Bind(new BsonDocument()).ExecuteScalar(document)).Should().Be(0);
            Compilations(() => BsonExpression.Create($"{left} {operation} {right}").ExecuteScalar(document)).Should().Be(0);
        }

        [Fact]
        public void Literals_are_not_compiled_or_cached()
        {
            using var direct = new DirectCompilation();

            foreach (var text in ExpressionTextGenerator.Literals)
            {
                var expected = direct.Run(() => BsonExpression.Create(text));
                BsonExpression literal = null;

                Compilations(() => literal = BsonExpression.Create(text)).Should().Be(0, text);

                foreach (var _ in Enumerable.Range(0, 2))
                {
                    BsonValue value = null, compiled = null;
                    var error = Record.Exception(() => compiled = expected.ExecuteScalar());
                    Compilations(() => Record.Exception(() => value = literal.ExecuteScalar())?.Message.Should().Be(error?.Message, text)).Should().Be(0, text);
                    (value?.Type).Should().Be(compiled?.Type, text);
                    if (value != null) JsonSerializer.Serialize(value).Should().Be(JsonSerializer.Serialize(compiled), text);
                }

                Cached(literal.Source).Should().BeNull(text);
            }
        }

        [Theory]
        [InlineData("5", true)]
        [InlineData("\"text\"", true)]
        [InlineData("[1,2]", false)]
        [InlineData("{a:1}", false)]
        [InlineData("[[1,2],{a:1}]", false)]
        public void Literals_return_the_same_instance_only_where_a_compiled_expression_does(string text, bool same)
        {
            using var direct = new DirectCompilation();

            foreach (var expression in new[] { BsonExpression.Create(text), direct.Run(() => BsonExpression.Create(text)) })
            {
                ReferenceEquals(expression.ExecuteScalar(), expression.ExecuteScalar()).Should().Be(same);
            }
        }

        [Fact]
        public void Changing_a_returned_literal_does_not_change_the_expression()
        {
            var array = BsonExpression.Create("[[1,2],{a:1}]");
            var first = array.ExecuteScalar().AsArray;
            first[0].AsArray.Add(3);
            first[1].AsDocument["a"] = 2;
            first.Clear();

            JsonSerializer.Serialize(array.ExecuteScalar()).Should().Be("[[1,2],{\"a\":1}]");
        }

        [Theory]
        [InlineData("{0} = @value")]
        [InlineData("{0} = @value OR {0} = 1")]
        [InlineData("{0} = @value AND {0} = 1")]
        public void Unexecuted_cached_expression_does_not_keep_the_parameters_of_a_caller(string format)
        {
            var text = format.Replace("{0}", "f" + Guid.NewGuid().ToString("N"));
            var parameters = CreateTwice(text);

            Collect();

            parameters.Any(x => x.IsAlive).Should().BeFalse();
            BsonExpression.Create(text, new BsonDocument { ["value"] = 1 }).ExecuteScalar(new BsonDocument()).AsBoolean.Should().BeFalse();
        }

        // The second use of a text puts its template into the process-wide cache.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static WeakReference[] CreateTwice(string text) => Enumerable.Range(0, 2).Select(_ =>
        {
            var parameters = new BsonDocument { ["value"] = new byte[1000] };
            BsonExpression.Create(text, parameters);
            return new WeakReference(parameters);
        }).ToArray();

        [Theory]
        [InlineData("{0} = 1")]
        [InlineData("{0} = 1 OR {0} = 2")]
        [InlineData("{0} > @low AND {0} < @high")]
        [InlineData("{0} IN [1, @low, @high]")]
        public async Task Racing_first_executions_compile_once_and_all_succeed(string format)
        {
            for (var round = 0; round < 20; round++)
            {
                var field = "f" + Guid.NewGuid().ToString("N");
                BsonExpression.Create(field);
                var shared = BsonExpression.Create(format.Replace("{0}", field), new BsonDocument { ["low"] = 0, ["high"] = 2 });
                var threads = 16;
                using var barrier = new Barrier(threads);

                var compilations = await Task.WhenAll(Enumerable.Range(0, threads).Select(index => Task.Factory.StartNew(() =>
                {
                    // Half of the threads use the same object, the others a copy of their own.
                    var mine = index % 2 == 0 ? shared : shared.Bind(new BsonDocument { ["low"] = 0, ["high"] = 2 });
                    barrier.SignalAndWait();
                    return Compilations(() =>
                    {
                        mine.ExecuteScalar(new BsonDocument { [field] = 1 }).AsBoolean.Should().BeTrue();
                        mine.ExecuteScalar(new BsonDocument { [field] = 7 }).AsBoolean.Should().BeFalse();
                    });
                }, TaskCreationOptions.LongRunning)));

                compilations.Sum().Should().Be(1);
            }
        }

        [Theory]
        [InlineData(BsonExpressionType.Equal)]
        [InlineData(BsonExpressionType.And)]
        public void Failed_first_compilation_is_tried_again(BsonExpressionType type)
        {
            var body = new FailingOnce();
            var expression = new BsonExpression
            {
                Source = "failing-" + Guid.NewGuid().ToString("N"), Type = type, IsScalar = true, Expression = body,
                Fields = new HashSet<string>(), Parameters = new BsonDocument()
            };
            BsonExpression.Compile(expression, new ExpressionContext());

            var first = Assert.Throws<InsufficientExecutionStackException>(() => expression.ExecuteScalar());
            first.Message.Should().Be("first");
            expression.ExecuteScalar().AsInt32.Should().Be(1);
        }

        [Theory]
        [InlineData("{0} = 1")]
        [InlineData("{0} = 1 OR {0} = 2")]
        public void Executed_expression_calls_the_compiled_delegate_directly(string format)
        {
            var expression = BsonExpression.Create(format.Replace("{0}", "f" + Guid.NewGuid().ToString("N")));
            object Function() => typeof(BsonExpression).GetField("_function", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(expression);
            Function().Should().NotBeAssignableTo<Delegate>();

            expression.ExecuteScalar(new BsonDocument());

            // Otherwise a scan pays for one more call per document.
            Function().Should().BeSameAs(Cached(expression.Source)).And.NotBeNull();
        }

        [Fact]
        public void Tree_is_released_after_the_compilation()
        {
            var expression = BsonExpression.Create("f" + Guid.NewGuid().ToString("N") + " = 1");
            // Copies in caches stay like this one: they share the pending compilation and are never executed themselves.
            var copy = expression.Bind(new BsonDocument());
            var tree = TakeTree(expression, copy);

            Collect();
            tree.IsAlive.Should().BeTrue("it is not compiled yet");

            expression.ExecuteScalar(new BsonDocument());

            Collect();
            tree.IsAlive.Should().BeFalse();
            GC.KeepAlive(copy);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static WeakReference TakeTree(params BsonExpression[] expressions)
        {
            var tree = new WeakReference(expressions[0].Expression);
            foreach (var expression in expressions) expression.Expression = null;
            return tree;
        }

        [Fact]
        public void An_equal_source_executed_in_between_does_not_replace_the_expression()
        {
            // These have the same Source, but ALL over a missing array is true and ALL over a missing value is not.
            var field = "f" + Guid.NewGuid().ToString("N");
            var array = BsonExpression.Create($"{field}[*] ALL = 1");
            var value = BsonExpression.Create($"{field} ALL = 1");
            value.Source.Should().Be(array.Source);

            value.ExecuteScalar(new BsonDocument()).AsBoolean.Should().BeFalse();
            array.ExecuteScalar(new BsonDocument()).AsBoolean.Should().BeTrue();
        }

        // litedb-org/LiteDB#3198: the first of these queries ended the process with a stack overflow.
        [Fact]
        public void Queries_with_rebuilt_predicates_run_their_original_operands()
        {
            using var db = new LiteDatabase(":memory:");
            var rows = db.GetCollection("rows");
            rows.Insert(Enumerable.Range(0, 40).Select(i => new BsonDocument { ["_id"] = i, ["a"] = i % 5, ["b"] = new string('x', i % 4), ["c"] = i % 2 }));

            // `OR false` and `AND true` disappear, so the planner builds a new predicate from the remaining operands.
            foreach (var tail in new[] { "(c = 1 OR false)", "(c = 1 AND true)" })
            {
                rows.Count($"(a = 1 OR LENGTH(b) = 2) AND {tail}").Should().Be(4);
                rows.Count($"LENGTH(b) = 2 AND {tail}").Should().Be(0);
                rows.Count($"LENGTH(b) = 3 AND {tail}").Should().Be(10);
                rows.Count($"((LENGTH(b) = 3 OR a = 1) AND a < 4) AND {tail}").Should().Be(10);
                rows.Count($"LENGTH(b) = 2 OR (LENGTH(b) = 3 AND {tail})").Should().Be(20);
            }
        }

        private static void Collect()
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }

        internal static int Compilations(Action action)
        {
            var before = BsonExpressionCompiler.Compilations;
            action();
            return BsonExpressionCompiler.Compilations - before;
        }

        private static CompiledExpressionCache Cache =>
            (CompiledExpressionCache)typeof(BsonExpression).GetField("_compiledCache", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);

        private static BsonExpressionScalarDelegate Cached(string source) => Cache.Get<BsonExpressionScalarDelegate>(source);

        /// <summary>
        /// In a cache filled by other tests, a new entry may evict one the test relies on, which is then compiled again.
        /// </summary>
        internal static void EmptyCache()
        {
            FieldInfo Field(string name) => typeof(CompiledExpressionCache).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);

            var entries = (Array)Field("_entries").GetValue(Cache);
            Array.Clear(entries, 0, entries.Length);
            Field("_count").SetValue(Cache, 0);
        }

        /// <summary>
        /// The expression as it was before deferral: every node is compiled when it is created.
        /// </summary>
        internal sealed class DirectCompilation : IDisposable
        {
            private readonly bool _previous = BsonExpression.DisableCompilationCache;

            internal T Run<T>(Func<T> create)
            {
                BsonExpression.DisableCompilationCache = true;
                try { return create(); }
                finally { BsonExpression.DisableCompilationCache = _previous; }
            }

            public void Dispose() => BsonExpression.DisableCompilationCache = _previous;
        }

        /// <summary>
        /// A node whose first compilation fails, like one that runs out of stack.
        /// </summary>
        private sealed class FailingOnce : Expression
        {
            private bool _failed;

            public override ExpressionType NodeType => ExpressionType.Extension;
            public override Type Type => typeof(BsonValue);
            public override bool CanReduce => true;

            public override Expression Reduce()
            {
                if (_failed) return Constant(new BsonValue(1));
                _failed = true;
                throw new InsufficientExecutionStackException("first");
            }
        }
    }
}
