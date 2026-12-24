using System;
using System.Collections;
using System.Linq;
using System.Reflection;

namespace LiteDB.AotTests;

/// <summary>A text of an entity with everything its members hold, for comparing entities of the same type.</summary>
internal static class NestedDescription
{
    public static string Of<T>(T entity) => Describe(entity);

    private static string Describe(object? value)
    {
        switch (value)
        {
            case string or byte[]:
                return GeneratedReadParityTests.DescribeValue(value);
            case IDictionary map:
                return value.GetType() + "{" + string.Join(",", map.Keys.Cast<object>().Select(key => key + ":" + Describe(map[key]))) + "}";
            case IEnumerable items:
                return value.GetType() + "[" + string.Join(",", items.Cast<object?>().Select(Describe)) + "]";
        }

        if (value is null || value.GetType().IsEnum || value.GetType().Namespace != typeof(NestedOrder).Namespace)
        {
            return GeneratedReadParityTests.DescribeValue(value);
        }

        return value.GetType().Name + "(" + string.Join("; ", value.GetType().GetProperties()
            .Where(property => property.GetIndexParameters().Length == 0 && !property.GetMethod!.IsStatic)
            .Select(property => property.Name + "=" + Read(property, value))) + ")";
    }

    private static string Read(PropertyInfo property, object entity)
    {
        try { return Describe(property.GetValue(entity)); }
        catch (TargetInvocationException error) { return error.InnerException!.Message; }
    }
}
