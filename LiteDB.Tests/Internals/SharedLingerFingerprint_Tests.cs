#if NET8_0_OR_GREATER
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Internals
{
    /// <summary>
    /// Shared linger slice S6 (design v2.3 section 6.3): the settings fingerprint that decides whether an
    /// opener may adopt a parked connection. Every property of <see cref="EngineSettings"/> is compared,
    /// refuses a fingerprint when set, or only exposes another compared property; nothing is unaccounted.
    /// </summary>
    public sealed class SharedLingerFingerprint_Tests
    {
        private static readonly PropertyInfo[] Properties = typeof(EngineSettings)
            .GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);

        private static EngineSettings Base() => new EngineSettings
        {
            Filename = Path.Combine(Path.GetTempPath(), "fingerprint.db"),
            SharedLinger = 1000,
        };

        public static IEnumerable<object[]> Compared => EngineSettings.FingerprintCompared.Select(name => new object[] { name });
        public static IEnumerable<object[]> RefusedWhenSet => EngineSettings.FingerprintRefusedWhenSet.Select(name => new object[] { name });

        [Fact]
        public void Every_settings_property_is_compared_refused_or_derived()
        {
            var compared = EngineSettings.FingerprintCompared;
            var refused = EngineSettings.FingerprintRefusedWhenSet;
            var derived = EngineSettings.FingerprintDerived;
            var listed = compared.Concat(refused).Concat(derived).ToArray();
            listed.Should().OnlyHaveUniqueItems("a property is in exactly one list");
            Properties.Select(property => property.Name).Should().BeEquivalentTo(listed,
                "a new EngineSettings property must be compared by the linger fingerprint, refuse it, or be declared derived");
        }

        // A list entry that the fingerprint does not really compare is caught here: changing that one
        // property from the base value must make the fingerprints differ.
        [Theory]
        [MemberData(nameof(Compared))]
        public void Changing_any_compared_property_changes_the_fingerprint(string name)
        {
            var property = Properties.Single(candidate => candidate.Name == name);
            var changed = Base();
            property.SetValue(changed, Different(property.PropertyType, property.GetValue(changed)));
            var baseline = Base().LingerFingerprint();
            baseline.Should().NotBeNull();
            var other = changed.LingerFingerprint();
            other.Should().NotBeNull(name + " is a value, not a resource");
            other.Equals(baseline).Should().BeFalse(name + " changed, so an opener with it must not adopt the parked connection");
            Base().LingerFingerprint().Equals(baseline).Should().BeTrue("equal settings give equal fingerprints");
        }

        [Theory]
        [MemberData(nameof(RefusedWhenSet))]
        public void Any_caller_delegate_stream_or_resource_means_no_fingerprint(string name)
        {
            var property = Properties.Single(candidate => candidate.Name == name);
            var settings = Base();
            property.SetValue(settings, Instance(property.PropertyType));
            settings.LingerFingerprint().Should().BeNull(name + " is set: a parked connection cannot be matched by value");
        }

        [Fact]
        public void Derived_properties_expose_a_compared_one()
        {
            var settings = Base();
            settings.SharedLingerMilliseconds = 1234;
            settings.SharedLinger.Should().Be(1234);
            EngineSettings.FingerprintCompared.Should().Contain(nameof(EngineSettings.SharedLinger));
        }

        [Theory]
        [InlineData(":memory:")]
        [InlineData(":temp:")]
        [InlineData("")]
        public void Settings_without_a_file_path_have_no_fingerprint(string filename)
        {
            var settings = Base();
            settings.Filename = filename;
            settings.LingerFingerprint().Should().BeNull();
        }

        [Fact]
        public void Password_is_compared_in_memory_and_a_relative_path_by_its_full_path()
        {
            var a = Base();
            var b = Base();
            a.Password = "secret";
            b.Password = "secret";
            a.LingerFingerprint().Should().Be(b.LingerFingerprint());
            b.Password = "Secret";
            a.LingerFingerprint().Should().NotBe(b.LingerFingerprint());
            var relative = Base();
            relative.Filename = Path.GetRelativePath(Environment.CurrentDirectory, Base().Filename);
            relative.LingerFingerprint().Should().Be(Base().LingerFingerprint());
        }

        // A value of the property's type that differs from current.
        private static object Different(Type type, object current)
        {
            var underlying = Nullable.GetUnderlyingType(type);
            if (underlying != null && current == null) return Different(underlying, Activator.CreateInstance(underlying));
            type = underlying ?? type;
            if (type == typeof(string)) return current is string text && text.Length > 0 ? text + ".other" : "other";
            if (type == typeof(bool)) return !(bool)current;
            if (type == typeof(int)) return (int)current + 1;
            if (type == typeof(long)) return (long)current + 1;
            if (type.IsEnum)
            {
                var values = Enum.GetValues(type).Cast<object>().ToArray();
                return values.First(value => !value.Equals(current));
            }
            if (type == typeof(Collation)) return Collation.Default; // any explicit value differs from none, on any culture
            if (type == typeof(TimeZoneInfo)) return TimeZoneInfo.Utc;
            throw new NotSupportedException("No changed value for " + type + "; extend the test with the new property type.");
        }

        // A non-null instance of a delegate, stream or resource type.
        private static object Instance(Type type)
        {
            if (typeof(Delegate).IsAssignableFrom(type))
            {
                var invoke = type.GetMethod("Invoke");
                var parameters = invoke.GetParameters().Select(parameter => Expression.Parameter(parameter.ParameterType)).ToArray();
                return Expression.Lambda(type, Expression.Default(invoke.ReturnType), parameters).Compile();
            }
            if (type == typeof(Stream)) return new MemoryStream();
            if (type == typeof(object)) return new object();
            if (type.IsInterface)
                type = typeof(EngineSettings).Assembly.GetTypes().First(candidate => !candidate.IsAbstract && type.IsAssignableFrom(candidate));
            // Never finalized: an uninitialized resource (native admission) must not run its finalizer.
            var instance = RuntimeHelpers.GetUninitializedObject(type);
            GC.SuppressFinalize(instance);
            return instance;
        }
    }
}
#endif
