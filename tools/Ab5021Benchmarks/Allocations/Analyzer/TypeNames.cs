using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Parsers.Clr;

namespace AllocAnalyzer;

/// <summary>
/// TypeID (method table) to name. The runtime logs a type once per process, the first time an
/// allocation of it is sampled, so most names are in the process-wide startup session
/// (process.nettrace) rather than in the per-scenario sessions. Array and generic instantiations
/// arrive with an empty name and their type parameters, and are composed here.
/// </summary>
internal static class TypeNames
{
    private static readonly Dictionary<ulong, (string Name, bool IsArray, ulong[] Parameters)> Types = new();

    public static void Collect(string nettrace)
    {
        using var source = new EventPipeEventSource(nettrace);
        source.Clr.TypeBulkType += Add;
        source.Process();
    }

    public static void Add(GCBulkTypeTraceData data)
    {
        for (var i = 0; i < data.Count; i++)
        {
            var value = data.Values(i);
            var parameters = Enumerable.Range(0, value.TypeParameterCount).Select(value.TypeParameterID).ToArray();
            Types[value.TypeID] = (value.TypeName, (value.Flags & TypeFlags.Array) != 0, parameters);
        }
    }

    public static string Name(ulong id) => Name(id, 0);

    private static string Name(ulong id, int depth)
    {
        if (!Types.TryGetValue(id, out var type)) return "type#" + id.ToString("x");
        if (depth > 8) return type.Name;
        if (type.IsArray && type.Parameters.Length == 1) return Name(type.Parameters[0], depth + 1) + "[]";
        if (type.Parameters.Length == 0 || type.Name.Contains('[')) return type.Name;
        var name = type.Name.Length > 0 ? type.Name : "?";
        return name + "[" + string.Join(",", type.Parameters.Select(p => Name(p, depth + 1))) + "]";
    }
}
