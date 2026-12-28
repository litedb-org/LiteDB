using System;
using System.Linq;

namespace LiteDB
{
    public partial class BsonMapper
    {
        internal bool MigrateLegacyFieldNames(BsonDocument document, Type type)
        {
            if (document == null) throw new ArgumentNullException(nameof(document));
            if (type == null) throw new ArgumentNullException(nameof(type));

            return MigrateLegacyValue(document, type);
        }

        private bool MigrateLegacyValue(BsonValue value, Type type)
        {
            if (value == null || value.IsNull) return false;

            type = Nullable.GetUnderlyingType(type) ?? type;

            if (IsSystemIndexType(type) && value.IsDocument)
            {
                return MigrateSystemIndexFields(value.AsDocument);
            }

            if (value.IsArray && Reflection.IsEnumerable(type) && !Reflection.IsDictionary(type))
            {
                var itemType = Reflection.GetListItemType(type);
                var changed = false;

                foreach (var item in value.AsArray)
                {
                    changed |= MigrateLegacyValue(item, itemType);
                }

                return changed;
            }

            if (!value.IsDocument) return false;
            if (type != typeof(object) &&
                (_customDeserializer.ContainsKey(type) || _customSerializer.ContainsKey(type)))
            {
                return false;
            }

            if (Reflection.IsDictionary(type))
            {
                return MigrateDictionaryValues(value.AsDocument, type);
            }

            if (type != typeof(object) &&
                (typeof(BsonValue).IsAssignableFrom(type) ||
                Reflection.IsSimpleType(type) || type.IsEnum))
            {
                return false;
            }

            var document = value.AsDocument;

            if (document.TryGetValue("_type", out var typeName) && typeName.IsString)
            {
                var actualType = _typeNameBinder.GetType(typeName.AsString);
                if (actualType == null) throw LiteException.InvalidTypedName(typeName.AsString);
                if (type != typeof(object) && !type.IsAssignableFrom(actualType))
                {
                    throw LiteException.DataTypeNotAssignable(type.FullName, actualType.FullName);
                }
                type = actualType;
            }
            else if (type == typeof(object))
            {
                return false;
            }

            if (_customDeserializer.ContainsKey(type) || _customSerializer.ContainsKey(type)) return false;
            if (Reflection.IsDictionary(type)) return MigrateDictionaryValues(document, type);

            return MigrateObjectFields(document, type);
        }

        private bool MigrateDictionaryValues(BsonDocument document, Type type)
        {
            Reflection.GetDictionaryTypes(type, out _, out var valueType);
            var changed = false;

            foreach (var element in document.GetElements())
            {
                changed |= MigrateLegacyValue(element.Value, valueType);
            }

            return changed;
        }

        private bool MigrateObjectFields(BsonDocument document, Type type)
        {
            var entity = this.GetEntityMapper(type);
            var changed = false;

            foreach (var member in entity.Members)
            {
                if (member.FieldName == null) continue;

                if (!member.HasExplicitFieldName && member.FieldName != "_id")
                {
                    foreach (var legacyFieldName in this.GetLegacyFieldNames(member.MemberName))
                    {
                        if (legacyFieldName == null ||
                            StringComparer.OrdinalIgnoreCase.Equals(legacyFieldName, member.FieldName) ||
                            IsLegacyFieldNameOwned(entity, member, legacyFieldName))
                        {
                            continue;
                        }

                        if (!document.TryGetValue(legacyFieldName, out var legacyValue)) continue;

                        if (document.ContainsKey(member.FieldName))
                        {
                            throw new InvalidOperationException(
                                $"Cannot migrate '{type.FullName}.{member.MemberName}': both '{legacyFieldName}' and '{member.FieldName}' exist.");
                        }

                        document[member.FieldName] = legacyValue;
                        document.Remove(legacyFieldName);
                        changed = true;
                        break;
                    }
                }

                if (member.Serialize != null || member.Deserialize != null || member.IsDbRef ||
                    !document.TryGetValue(member.FieldName, out var memberValue))
                {
                    continue;
                }

                changed |= MigrateLegacyValue(memberValue, member.DataType);
            }

            return changed;
        }

        private bool MigrateSystemIndexFields(BsonDocument document)
        {
            var changed = false;

            foreach (var fieldName in new[] { "Value", "IsFromEnd" })
            {
                var resolvedName = this.ResolveFieldName(fieldName);
                var otherFieldName = fieldName == "Value" ? "IsFromEnd" : "Value";
                var otherResolvedName = this.ResolveFieldName(otherFieldName);

                foreach (var legacyFieldName in this.GetLegacyFieldNames(fieldName))
                {
                    if (legacyFieldName == null ||
                        StringComparer.OrdinalIgnoreCase.Equals(legacyFieldName, resolvedName) ||
                        StringComparer.OrdinalIgnoreCase.Equals(legacyFieldName, otherResolvedName) ||
                        !document.TryGetValue(legacyFieldName, out var legacyValue))
                    {
                        continue;
                    }

                    if (document.ContainsKey(resolvedName))
                    {
                        throw new InvalidOperationException(
                            $"Cannot migrate System.Index: both '{legacyFieldName}' and '{resolvedName}' exist.");
                    }

                    document[resolvedName] = legacyValue;
                    document.Remove(legacyFieldName);
                    changed = true;
                    break;
                }
            }

            return changed;
        }
    }
}
