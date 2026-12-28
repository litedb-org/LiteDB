# Culture-independent mapper field names

`UseCamelCase()` and `UseLowerCaseDelimiter()` now resolve names invariantly.
Older versions running under Turkish culture could store names such as
`\u0131sActive` and `\u0131dentity`. Since the database does not record which
culture produced its field names, opening it with the invariant resolver cannot
automatically preserve typed queries or existing secondary indexes.

## Keep an existing database working

Until a collection is migrated, configure its database with the matching legacy
resolver:

```csharp
var mapper = new BsonMapper().UseLegacyTurkishCamelCase();
using var db = new LiteDatabase("data.db", mapper);
```

For databases that used `UseLowerCaseDelimiter()`, use
`UseLegacyTurkishLowerCaseDelimiter()`. These resolvers reproduce the prior
Turkish field spellings without requiring Turkish culture data to be installed.
They keep serialization, typed queries, and index expressions on the same old
names. Do not use the read-only legacy alias fallback as a substitute: it only
helps deserialization.

## Migrate a collection

Back up the database and stop other writers before migration. Migrate each typed
collection with an invariant mapper. The method changes document fields, drops
the collection's secondary indexes, and invokes the callback to recreate them
inside one LiteDB transaction:

```csharp
using System.Linq;

var mapper = new BsonMapper().UseCamelCase();
using var db = new LiteDatabase("data.db", mapper);

db.MigrateLegacyFieldNames<Customer>("customers", (collection, oldIndexes) =>
{
    var identityIndex = oldIndexes.SingleOrDefault(x => x["name"].AsString == "identity");
    if (identityIndex != null)
    {
        collection.EnsureIndex(
            identityIndex["name"].AsString,
            customer => customer.Identity,
            identityIndex["unique"].AsBoolean);
    }
});
```

The callback receives the prior `$indexes` rows so applications can preserve
index names and uniqueness while providing typed selectors that produce the new
field paths. Recreate every previous secondary index, including vector indexes
with their original options. LiteDB verifies that each previous index name,
type, and uniqueness constraint is present before committing. If conversion or
index creation fails (including a newly detected unique-key conflict), the
transaction rolls back both the document changes and index changes. A later
open therefore sees the prior schema, not a partially migrated collection.

The operation is per collection and typed mapping. It preserves unrelated BSON
fields, detects a document that contains both the old and new spelling rather
than overwriting either, and does not rewrite explicit `[BsonField]` names,
dictionary keys, or custom-serialized values. Untyped object documents without
a mapper `_type` discriminator are also left unchanged. Resolve such custom
shapes separately before migration. A collection with secondary indexes
requires a recreation callback; a collection with no changed documents is left
untouched.

Large migrations use a single transaction and may exceed configured transaction
or database size limits. On such failure, the transaction is rolled back; adjust
the relevant limits or migrate a smaller collection before retrying. Keep the
legacy resolver configured until every affected collection has been migrated.
