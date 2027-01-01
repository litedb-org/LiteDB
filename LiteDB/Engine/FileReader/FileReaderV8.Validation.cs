using System;
using System.IO;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    internal partial class FileReaderV8
    {
        // Damaged names and expressions would stop the import of every document, because the new database refuses them
        private static bool IsCollectionName(string name) => name.IsWord() && !name.StartsWith("$");

        private static void ValidateIndex(CollectionIndex index)
        {
            ENSURE(index.Name.Length <= INDEX_NAME_MAX_LENGTH && index.Name.IsWord() && !index.Name.StartsWith("$"), "Invalid index name");
            ENSURE(index.IndexType <= 1, "Unknown index type {0}", index.IndexType);
            ENSURE(index.HasValidUnique, "Invalid unique flag");
            ENSURE(index.BsonExpr.IsIndexable && (index.BsonExpr.IsScalar || !index.Unique), "Invalid index expression {0}", index.Expression);
        }
    }
}
