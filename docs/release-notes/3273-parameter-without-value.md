## Breaking change: a parameter without a value is an error (#3273)

An expression that uses a parameter without a value now throws a `LiteException` that names the parameter. Released
versions read it as null, and every value is greater than null. So a typing error selected other documents:

```csharp
rows.DeleteMany("N > @mni", new BsonDocument { ["min"] = 5 }); // 5.0.21: deletes every document with a value in N
```

The same happened with a forgotten argument, and with an expression that was converted to a string, because its text does
not contain the values. The rule holds for `Find`, `Count`, `Exists`, `UpdateMany`, `DeleteMany` and SQL, including
`EXPLAIN` and `GetPlan()`. They are refused before they read or change anything, also if the collection is empty, and a
transaction that you opened stays open. Only the SQL text inside `$query('...')`, which cannot get values, is checked when
it runs; like its other errors, this one rolls back the transaction of a command that writes. An expression that you
execute yourself throws when it reads the parameter.

If you left a parameter out to compare with null, pass the null: `["name"] = BsonValue.Null`. `@key` in a grouped query
still needs no value. An index whose `MAP`, `FILTER` or `SORT` uses a parameter, which released versions accepted,
keeps its keys, so files need no change. Queries no longer use such an index: they used it for any value of the parameter,
although its keys belong to null, so that `Find` and `DeleteMany` selected wrong documents. You can drop it.

`WhereNear` and `TopKNear` ignored the values of parameters, captured variables and constants in a condition, such as
`x => x.Kind == 1 ? x.V : x.W`, in the vector expression. They now refuse such an expression.
