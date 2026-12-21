using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

using Xunit;

namespace LiteDB.AotTestHost
{
    /// <summary>
    /// xunit class fixtures (IClassFixture&lt;T&gt;) and collection fixtures (ICollectionFixture&lt;T&gt; on the
    /// [CollectionDefinition] named by a test class's [Collection]). A fixture is created before the first test that
    /// needs it, passed to constructor parameters of its type, and disposed when the run ends. xunit disposes a
    /// fixture after its class or collection; the tests here only use fixtures to prepare the environment
    /// (for example a private XDG_RUNTIME_DIR), so keeping them for the rest of the run is equivalent.
    /// </summary>
    internal sealed class Fixtures : IDisposable
    {
        private readonly Dictionary<string, Type> _definitions;
        private readonly Dictionary<Type, object> _instances = new Dictionary<Type, object>();

        internal Fixtures(Assembly assembly)
        {
            _definitions = new Dictionary<string, Type>(StringComparer.Ordinal);

            foreach (var type in assembly.GetTypes())
            {
                var name = ConstructorArgument(type, typeof(CollectionDefinitionAttribute)) as string;
                if (name != null) _definitions[name] = type;
            }
        }

        /// <summary>Creates the fixtures a test class needs, in a stable order.</summary>
        internal IReadOnlyList<object> For(Type testClass)
        {
            var fixtureTypes = FixtureTypes(testClass, typeof(IClassFixture<>)).ToList();

            var collection = ConstructorArgument(testClass, typeof(CollectionAttribute));
            var definition = collection as Type ??
                (collection is string name && _definitions.TryGetValue(name, out var defined) ? defined : null);
            if (definition != null) fixtureTypes.AddRange(FixtureTypes(definition, typeof(ICollectionFixture<>)));

            return fixtureTypes.Select(Get).ToList();
        }

        public void Dispose()
        {
            foreach (var instance in _instances.Values.Reverse())
            {
                (instance as IDisposable)?.Dispose();
            }

            _instances.Clear();
        }

        private object Get(Type fixtureType)
        {
            if (_instances.TryGetValue(fixtureType, out var instance)) return instance;

            instance = Activator.CreateInstance(fixtureType);
            _instances.Add(fixtureType, instance);
            return instance;
        }

        private static IEnumerable<Type> FixtureTypes(Type type, Type fixtureInterface)
        {
            return type.GetInterfaces()
                .Where(candidate => candidate.IsGenericType && candidate.GetGenericTypeDefinition() == fixtureInterface)
                .Select(candidate => candidate.GetGenericArguments()[0])
                .OrderBy(candidate => candidate.FullName, StringComparer.Ordinal);
        }

        // xunit v2 keeps collection names only as constructor arguments, not as properties.
        private static object ConstructorArgument(Type type, Type attributeType)
        {
            var data = type.GetCustomAttributesData().FirstOrDefault(attribute => attribute.AttributeType == attributeType);
            return data != null && data.ConstructorArguments.Count > 0 ? data.ConstructorArguments[0].Value : null;
        }
    }
}
