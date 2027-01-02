using System;
using System.Collections.Generic;
using System.Reflection;

namespace LiteDB
{
    public partial class BsonMapper
    {
        [System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode(AotCompatibility.RuntimeModelMapping)]
        [System.Diagnostics.CodeAnalysis.RequiresDynamicCode(AotCompatibility.RuntimeTypeConstruction)]
        private object DeserializeSystemIndex(Type type, BsonDocument value)
        {
            return Activator.CreateInstance(
                type,
                GetSystemIndexField(value, "Value").AsInt32,
                GetSystemIndexField(value, "IsFromEnd").AsBoolean);
        }

        private static bool IsSystemIndexType(Type type)
        {
            return type.FullName == "System.Index" &&
                type.GetTypeInfo().IsValueType &&
                type.Assembly == typeof(object).Assembly;
        }

        private BsonValue GetSystemIndexField(BsonDocument value, string fieldName)
        {
            var resolvedFieldName = this.ResolveFieldName(fieldName);

            if (value.TryGetValue(resolvedFieldName, out var resolvedValue))
            {
                return resolvedValue;
            }

            return value[fieldName];
        }
    }
}
