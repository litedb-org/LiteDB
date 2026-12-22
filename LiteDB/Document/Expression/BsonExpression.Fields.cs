using System;
using System.Collections.Generic;
using System.Threading;

namespace LiteDB
{
    public sealed partial class BsonExpression
    {
        // Shared by every bound copy of an expression, including cached templates. Nothing may
        // change this set once it is assigned, and it must never leave the library.
        private HashSet<string> _sharedFields;

        // This expression's own copy, made by the first public read. A caller may change it, and
        // that change applies to this expression and to what is bound from it later.
        private HashSet<string> _callerFields;

        /// <summary>
        /// Fill this hashset with all fields used in root level of document (be used to partial deserialize) - "$" means all fields
        /// </summary>
        public HashSet<string> Fields
        {
            get
            {
                var fields = Volatile.Read(ref _callerFields);
                if (fields != null || _sharedFields == null) return fields;

                // Concurrent first reads must agree on one copy, or one of them would lose its changes.
                fields = CopyFields(_sharedFields);
                return Interlocked.CompareExchange(ref _callerFields, fields, null) ?? fields;
            }
            internal set
            {
                _sharedFields = value;
                _callerFields = null;
            }
        }

        /// <summary>
        /// The same fields as <see cref="Fields"/> without a copy. For reading inside the library only:
        /// never change this set, and never return it to a caller.
        /// </summary>
        internal HashSet<string> UsedFields => Volatile.Read(ref _callerFields) ?? _sharedFields;

        /// <summary>
        /// Get a set another expression can keep: later changes to <see cref="Fields"/> do not reach it.
        /// </summary>
        internal HashSet<string> ShareFields()
        {
            var fields = Volatile.Read(ref _callerFields);
            return fields == null ? _sharedFields : CopyFields(fields);
        }

        private static HashSet<string> CopyFields(HashSet<string> fields) =>
            new HashSet<string>(fields, StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Get default field name when need convert simple BsonValue into BsonDocument
        /// </summary>
        internal string DefaultFieldName()
        {
            string name = null;

            foreach (var field in this.UsedFields)
            {
                if (field != "$") name = name == null ? field : name + "_" + field;
            }

            return string.IsNullOrEmpty(name) ? "expr" : name;
        }
    }
}
