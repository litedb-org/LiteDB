using System;
using System.Collections.Concurrent;
using System.Linq;

namespace LiteDB
{
    public partial class BsonMapper
    {
        private readonly ConcurrentDictionary<Type, (EntityMapper Entity, IGeneratedEntityMap Map)> _generatedNestedMaps =
            new ConcurrentDictionary<Type, (EntityMapper, IGeneratedEntityMap)>();

        /// <summary>
        /// Registers what expressions on generated collections need to know about an entity that other entities hold.
        /// It does not make a generated collection of <typeparamref name="T"/> available. Only generated code should
        /// use it. Several assemblies can register the same type; the first registration stays.
        /// </summary>
        /// <typeparam name="T">The type of the nested entity.</typeparam>
        /// <param name="entity">The members of the entity and their BSON field names.</param>
        /// <param name="map">Converts between <typeparamref name="T"/> and the documents stored for nested entities.</param>
        /// <exception cref="ArgumentNullException">Thrown when an argument is <see langword="null"/>.</exception>
        public void RegisterGeneratedNestedMap<T>(EntityMapper entity, GeneratedEntityMap<T> map)
        {
            Utils.Reachability.Sometimes("api:BsonMapper.RegisterGeneratedNestedMap");
            if (entity == null) throw new ArgumentNullException(nameof(entity));
            if (map == null) throw new ArgumentNullException(nameof(map));

            _generatedNestedMaps.TryAdd(typeof(T), (entity, map));
        }

        /// <param name="type">The type of an entity.</param>
        /// <param name="isNested">Whether another entity holds it, which matters for an annotated type.</param>
        internal EntityMapper GetGeneratedEntityMapper(Type type, bool isNested = false)
        {
            if (isNested && _generatedNestedMaps.TryGetValue(type, out var held))
            {
                return held.Entity;
            }

            if (_generatedEntities.TryGetValue(type, out var entityMapper))
            {
                return entityMapper;
            }

            if (_generatedNestedMaps.TryGetValue(type, out var nested))
            {
                return nested.Entity;
            }

            throw new InvalidOperationException($"No source-generated entity mapper is registered for '{type.FullName}'.");
        }

        /// <summary>How to read the entities an expression selects: whole ones, or ones nested in the collection's entity.</summary>
        internal bool TryGetGeneratedProjection<T>(out Func<BsonValue, T> deserialize)
        {
            if (!this.TryGetGeneratedExecutionMap<T>(out var map) && _generatedNestedMaps.TryGetValue(typeof(T), out var nested))
            {
                map = nested.Map as GeneratedEntityMap<T>;
            }

            deserialize = null;
            if (map == null) return false;

            var options = this.ValidateGeneratedExecutionConfiguration(map);
            deserialize = value =>
            {
                // An expression that gives no document, such as a member that is null, comes wrapped in one.
                if (value is BsonDocument { IsProjectionValue: true } wrapper) value = wrapper[wrapper.Keys.First()];
                return value.IsNull ? default : map.Deserialize((BsonDocument)value, options);
            };
            return true;
        }
    }
}
