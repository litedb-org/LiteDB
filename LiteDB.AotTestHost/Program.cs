using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

using Xunit;
using Xunit.Abstractions;
using Xunit.Sdk;

namespace LiteDB.AotTestHost
{
    /// <summary>
    /// A minimal xunit v2 runner for the features LiteDB.Tests uses: Fact, Theory with InlineData/MemberData,
    /// Skip, an optional ITestOutputHelper constructor argument, IDisposable, Task-returning tests, and class and
    /// collection fixtures. Tests run sequentially in a worker process (see <see cref="Supervisor"/>).
    /// Usage: LiteDB.Tests [results-file] [name-filter]. AOT_TEST_SHARD=i/n selects a shard (see <see cref="Shard"/>),
    /// AOT_TEST_NAMES=&lt;file&gt; exact test names, and AOT_TEST_LIST=1 lists the selection without running it.
    /// </summary>
    internal static class Program
    {
        private static readonly TimeSpan TestTimeout = TimeSpan.FromMinutes(5);
        internal const int TimeoutExitCode = 3;
        private static Fixtures _fixtures;
        private static volatile string _running;
        private static volatile string _reachedUnixAotGuard;

        private static int Main(string[] args)
        {
            if (args.Length > 0 && args[0] == Supervisor.WorkerSwitch)
            {
                return Work(Path.GetFullPath(args[1]), args[2], args[3], NullIfEmpty(args[4]), NullIfEmpty(args[5]));
            }

            var resultsPath = Path.GetFullPath(args.Length > 0 ? args[0] : "aot-test-results.tsv");
            var filter = args.Length > 1 ? args[1] : null;

            if (Environment.GetEnvironmentVariable(ListVariable) == "1")
            {
                // Discovery only: the names this build would run, one per line.
                File.WriteAllLines(resultsPath, Select(filter).Select(test => test.Name));
                return 0;
            }

            return Supervisor.Run(resultsPath, filter);
        }

        /// <summary>AOT_TEST_LIST=1 writes the selected test names instead of running them.</summary>
        private const string ListVariable = "AOT_TEST_LIST";

        /// <summary>AOT_TEST_NAMES=&lt;file&gt; runs only the tests named in the file (one name per line, exact).</summary>
        private const string NamesVariable = "AOT_TEST_NAMES";

        private static IEnumerable<TestCase> Select(string filter)
        {
            var namesFile = Environment.GetEnvironmentVariable(NamesVariable);
            var names = string.IsNullOrEmpty(namesFile)
                ? null
                : new HashSet<string>(File.ReadAllLines(namesFile).Select(line => line.Trim()).Where(line => line.Length > 0), StringComparer.Ordinal);

            return Shard.Select(Discover(), test => test.Type)
                .Where(test => names == null || names.Contains(test.Name))
                .Where(test => filter == null || test.Name.Contains(filter, StringComparison.OrdinalIgnoreCase));
        }

        private static string NullIfEmpty(string value) => string.IsNullOrEmpty(value) ? null : value;

        /// <summary>
        /// Runs the tests after <paramref name="resumeAfter"/>, appending each outcome to the results file as soon as
        /// it is known, so a crash loses nothing that was measured.
        /// </summary>
        private static int Work(string resultsPath, string progressPath, string crashPath, string filter, string resumeAfter)
        {
            AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            {
                var detail = e.ExceptionObject is Exception exception ? Describe(exception) : Convert.ToString(e.ExceptionObject);
                File.WriteAllText(crashPath, $"{_running}\t{detail}");
                Console.WriteLine($"UNHANDLED during {_running}: {detail}");
            };

            // Shared and coordinated connections are refused under Native AOT on Unix. A test that needs one often
            // observes the refusal through an assertion on another exception type ("but found
            // System.PlatformNotSupportedException"), so note that it reached the guard. Run() adds the guard's text
            // only to a failure that observed it; the validation script accepts only failures with that exact text.
            AppDomain.CurrentDomain.FirstChanceException += (_, e) =>
            {
                if (e.Exception is PlatformNotSupportedException && e.Exception.Message == SharedMutexFactory.UnsupportedNativeAotMessage)
                    _reachedUnixAotGuard = _running;
            };

            // Several tests open "../../../Resources/<file>" relative to the working directory, which for the
            // xunit runner is bin/<configuration>/<framework>. Recreate that depth below the copied Resources.
            var workingDirectory = Path.Combine(AppContext.BaseDirectory, "work", "configuration", "framework");
            Directory.CreateDirectory(workingDirectory);
            Directory.SetCurrentDirectory(workingDirectory);

            _fixtures = new Fixtures(typeof(Program).Assembly);
            var tests = Select(filter);

            foreach (var test in Supervisor.SkipThrough(tests, test => test.Name, resumeAfter))
            {
                _running = test.Name;
                File.WriteAllText(progressPath, test.Name);
                var result = Run(test);

                if (result.Outcome == Outcome.Timeout)
                {
                    // A hung test cannot be aborted, so the run ends here. Keep what was measured, record the
                    // test as failed, and exit non-zero so the validation script reports it by name.
                    Append(resultsPath, result with { Outcome = Outcome.Fail });
                    Console.WriteLine($"TIMEOUT {result.Name}: {result.Detail}");
                    Environment.Exit(TimeoutExitCode);
                }

                Append(resultsPath, result);

                if (result.Outcome == Outcome.Fail)
                {
                    Console.WriteLine($"FAIL {result.Name}: {result.Detail}");
                }
            }

            _running = null;
            File.Delete(progressPath);
            _fixtures.Dispose();
            return 0;
        }

        private static void Append(string path, TestResult result)
        {
            File.AppendAllLines(path, new[] { $"{result.Outcome}\t{result.Name}\t{result.Detail}" });
        }

        /// <summary>Sorts the results file and prints the summary. Returns <paramref name="exitCode"/>.</summary>
        internal static int Finish(string resultsPath, Stopwatch clock, int exitCode)
        {
            var results = (File.Exists(resultsPath) ? File.ReadAllLines(resultsPath) : Array.Empty<string>())
                .Select(line => line.Split('\t', 3))
                .Where(parts => parts.Length == 3)
                .Select(parts => new TestResult(parts[1], Enum.Parse<Outcome>(parts[0]), parts[2]))
                .ToList();

            File.WriteAllLines(resultsPath, results
                .OrderBy(result => result.Name, StringComparer.Ordinal)
                .Select(result => $"{result.Outcome}\t{result.Name}\t{result.Detail}"));

            if (exitCode != 0) return exitCode;

            Console.WriteLine();
            foreach (var group in results.GroupBy(result => result.Area).OrderBy(group => group.Key, StringComparer.Ordinal))
            {
                Console.WriteLine($"{group.Key,-14} pass={group.Count(r => r.Outcome == Outcome.Pass),4} fail={group.Count(r => r.Outcome == Outcome.Fail),4} skip={group.Count(r => r.Outcome == Outcome.Skip),4}");
            }

            Console.WriteLine($"TOTAL pass={results.Count(r => r.Outcome == Outcome.Pass)} fail={results.Count(r => r.Outcome == Outcome.Fail)} skip={results.Count(r => r.Outcome == Outcome.Skip)} in {clock.Elapsed.TotalSeconds:F0}s");
            Console.WriteLine($"Dynamic code supported: {System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported}");

            // The exit code only reports that the run completed; outcomes are compared by the validation script.
            return 0;
        }

        private static IEnumerable<TestCase> Discover()
        {
            var types = typeof(Program).Assembly.GetTypes()
                .Where(type => type.IsClass && type.IsAbstract == false && type.IsGenericTypeDefinition == false)
                .OrderBy(type => type.FullName, StringComparer.Ordinal);

            foreach (var type in types)
            {
                var methods = type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static)
                    .OrderBy(method => method.Name, StringComparer.Ordinal);

                foreach (var method in methods)
                {
                    var fact = method.GetCustomAttribute<FactAttribute>();
                    if (fact == null) continue;

                    var name = $"{type.FullName}.{method.Name}";

                    if (fact is TheoryAttribute)
                    {
                        var rows = ReadTheoryRows(method, out var error);

                        if (error != null)
                        {
                            yield return new TestCase(type, method, null, name, fact.Skip, error);
                            continue;
                        }

                        for (var row = 0; row < rows.Length; row++)
                        {
                            yield return new TestCase(type, method, rows[row], $"{name}[{row}]", fact.Skip, null);
                        }
                    }
                    else
                    {
                        yield return new TestCase(type, method, Array.Empty<object>(), name, fact.Skip, null);
                    }
                }
            }
        }

        private static object[][] ReadTheoryRows(MethodInfo method, out string error)
        {
            try
            {
                error = null;
                return method.GetCustomAttributes<DataAttribute>().SelectMany(data => data.GetData(method)).ToArray();
            }
            catch (Exception exception)
            {
                error = Describe(exception);
                return null;
            }
        }

        private static TestResult Run(TestCase test)
        {
            if (test.Skip != null) return new TestResult(test.Name, Outcome.Skip, test.Skip);
            if (test.DiscoveryError != null) return new TestResult(test.Name, Outcome.Fail, "theory data: " + test.DiscoveryError);

            Exception failure = null;
            var worker = new Thread(() =>
            {
                try
                {
                    Execute(test);
                }
                catch (Exception exception)
                {
                    failure = exception;
                }
            })
            { IsBackground = true };

            worker.Start();

            if (worker.Join(TestTimeout) == false)
            {
                return new TestResult(test.Name, Outcome.Timeout, $"exceeded {TestTimeout.TotalMinutes:F0} minutes");
            }

            if (failure != null)
            {
                Console.WriteLine($"DETAIL {test.Name}: {failure}");
            }

            if (failure == null) return new TestResult(test.Name, Outcome.Pass, string.Empty);

            var detail = Describe(failure);
            if (_reachedUnixAotGuard == test.Name && !detail.Contains(SharedMutexFactory.UnsupportedNativeAotMessage, StringComparison.Ordinal) &&
                ObservedGuard(failure, detail))
            {
                detail += " | the test reached the Unix Native AOT guard: PlatformNotSupportedException: " + SharedMutexFactory.UnsupportedNativeAotMessage;
            }

            return new TestResult(test.Name, Outcome.Fail, detail);
        }

        private static void Execute(TestCase test)
        {
            object instance = null;

            try
            {
                if (test.Method.IsStatic == false)
                {
                    var constructor = test.Type.GetConstructors().Single();
                    var fixtures = _fixtures.For(test.Type);
                    var arguments = constructor.GetParameters()
                        .Select(parameter => parameter.ParameterType == typeof(ITestOutputHelper)
                            ? (object)new NullOutput()
                            : fixtures.FirstOrDefault(parameter.ParameterType.IsInstanceOfType))
                        .ToArray();
                    instance = constructor.Invoke(arguments);
                }

                var result = test.Method.Invoke(instance, ConvertArguments(test.Method, test.Arguments));

                if (result is Task task)
                {
                    task.GetAwaiter().GetResult();
                }
            }
            catch (TargetInvocationException exception) when (exception.InnerException != null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(exception.InnerException).Throw();
            }
            finally
            {
                (instance as IDisposable)?.Dispose();
            }
        }

        /// <summary>
        /// xunit converts InlineData literals, packs params arrays, and fills optional parameters.
        /// </summary>
        private static object[] ConvertArguments(MethodInfo method, object[] supplied)
        {
            // [InlineData(null)] binds null to the params array itself; xunit treats it as one null argument.
            supplied ??= new object[] { null };

            var parameters = method.GetParameters();
            var converted = new object[parameters.Length];

            for (var i = 0; i < parameters.Length; i++)
            {
                var parameter = parameters[i];

                if (parameter.GetCustomAttribute<ParamArrayAttribute>() != null &&
                    !(supplied.Length == parameters.Length &&
                      (supplied[i] == null || parameter.ParameterType.IsInstanceOfType(supplied[i]))))
                {
                    var elementType = parameter.ParameterType.GetElementType();
                    var values = Array.CreateInstance(elementType, Math.Max(0, supplied.Length - i));
                    for (var j = 0; j < values.Length; j++)
                        values.SetValue(ConvertArgument(supplied[i + j], elementType), j);
                    converted[i] = values;
                    continue;
                }

                if (i >= supplied.Length)
                {
                    converted[i] = parameter.HasDefaultValue ? parameter.DefaultValue : null;
                    continue;
                }

                converted[i] = ConvertArgument(supplied[i], parameter.ParameterType);
            }

            return converted;
        }

        private static object ConvertArgument(object value, Type parameterType)
        {
            var target = Nullable.GetUnderlyingType(parameterType) ?? parameterType;
            if (value == null || target.IsInstanceOfType(value)) return value;
            return target.IsEnum ? Enum.ToObject(target, value) :
                Convert.ChangeType(value, target, System.Globalization.CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// Whether the failure is the guard's refusal: the guard exception is in its chain (including every
        /// exception of an AggregateException), or an assertion reports that it found a
        /// PlatformNotSupportedException where it expected another type. A failure that does not mention the
        /// refusal (a wait that timed out because a background task was refused, cleanup that fails afterwards)
        /// is not accepted for having reached the guard; it is run again under the JIT and has to be listed as
        /// unix-aot-guard-masked in known-aot-differences.tsv.
        /// </summary>
        private static bool ObservedGuard(Exception failure, string detail)
        {
            if (detail.Contains("found System.PlatformNotSupportedException", StringComparison.Ordinal) ||
                detail.Contains("but System.PlatformNotSupportedException is not", StringComparison.Ordinal))
            {
                return true;
            }

            var pending = new Stack<Exception>();
            pending.Push(failure);
            while (pending.Count > 0)
            {
                var exception = pending.Pop();
                if (exception is PlatformNotSupportedException && exception.Message == SharedMutexFactory.UnsupportedNativeAotMessage) return true;
                if (exception is AggregateException aggregate)
                {
                    foreach (var inner in aggregate.InnerExceptions) pending.Push(inner);
                }
                else if (exception.InnerException != null)
                {
                    pending.Push(exception.InnerException);
                }
            }

            return false;
        }

        private static string Describe(Exception exception)
        {
            var text = $"{exception.GetType().Name}: {exception.Message}";

            // Reflection and type-initializer wrappers hide the actual cause.
            for (var inner = exception.InnerException; inner != null; inner = inner.InnerException)
            {
                text += $" ---> {inner.GetType().Name}: {inner.Message}";
            }

            return text.Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ');
        }

        private enum Outcome
        {
            Pass,
            Fail,
            Skip,
            Timeout
        }

        private sealed record TestCase(Type Type, MethodInfo Method, object[] Arguments, string Name, string Skip, string DiscoveryError);

        private sealed record TestResult(string Name, Outcome Outcome, string Detail)
        {
            // LiteDB.Tests.<Area>.<Class>.<Method>
            public string Area => Name.Split('.').Skip(2).FirstOrDefault() ?? "(root)";
        }

        private sealed class NullOutput : ITestOutputHelper
        {
            public void WriteLine(string message)
            {
            }

            public void WriteLine(string format, params object[] args)
            {
            }
        }
    }
}
