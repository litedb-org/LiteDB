using System;
using System.Collections.Generic;
using System.Linq;

using LiteDB.SourceGenerator.Models;

namespace LiteDB.SourceGenerator.Emission;

/// <summary>
/// The nested entities and collections of all models. Each has one set of generated methods, whose names end with its
/// position here. Both lists are ordered by type name, so the output depends on the models only.
/// </summary>
internal sealed class GeneratedShapes
{
    private readonly Dictionary<string, int> _entities;
    private readonly Dictionary<string, int> _collections;

    public GeneratedShapes(IReadOnlyList<ModelDescriptor> models)
    {
        Entities = models.SelectMany(static model => model.Nested)
            .GroupBy(static model => model.TypeName, StringComparer.Ordinal)
            .OrderBy(static group => group.Key, StringComparer.Ordinal)
            .Select(static group => group.First())
            .ToArray();
        Collections = models.Concat(Entities).SelectMany(static model => model.Properties)
            .SelectMany(static property => GetCollections(property.Value))
            .GroupBy(static value => value.TypeName, StringComparer.Ordinal)
            .OrderBy(static group => group.Key, StringComparer.Ordinal)
            .Select(static group => group.First())
            .ToArray();
        _entities = Entities.Select(static (model, index) => (model.TypeName, index)).ToDictionary(static item => item.TypeName, static item => item.index, StringComparer.Ordinal);
        _collections = Collections.Select(static (value, index) => (value.TypeName, index)).ToDictionary(static item => item.TypeName, static item => item.index, StringComparer.Ordinal);
    }

    public IReadOnlyList<ModelDescriptor> Entities { get; }

    public IReadOnlyList<ValueDescriptor> Collections { get; }

    /// <summary>What the names of the methods for a nested entity or a collection end with.</summary>
    public string GetSuffix(ValueDescriptor value) => value.Kind == PropertyKind.Entity
        ? "Nested" + _entities[value.TypeName]
        : "Collection" + _collections[value.TypeName];

    /// <summary>
    /// The entities a model reads field by field: itself, then those it reaches without passing a dictionary.
    /// </summary>
    public List<ModelDescriptor> GetReachableEntities(ModelDescriptor model)
    {
        var result = new List<ModelDescriptor> { model };
        var known = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < result.Count; index++)
        {
            foreach (var property in result[index].Properties)
            {
                if (property.HasSetter && property.Value.EntityTypeName is { } name && known.Add(name))
                {
                    result.Add(Entities[_entities[name]]);
                }
            }
        }

        return result;
    }

    private static IEnumerable<ValueDescriptor> GetCollections(ValueDescriptor? value)
    {
        for (; value is not null; value = value.Item)
        {
            if (value.IsCollection)
            {
                yield return value;
            }
        }
    }
}
