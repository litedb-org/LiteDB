# Repository bulk overloads in v6

`LiteRepository` has array and `List<T>` overloads for `Insert`, `Update`, and
`Upsert`. For example, `repo.Insert(items)` where `items` is an `Item[]` inserts
individual `Item` documents and returns their count. In 5.0.21, generic inference
selected the single-entity overload with `T = Item[]`, which failed during
serialization.

All six overloads delegate to the existing `IEnumerable<T>` implementations and
preserve `collectionName`. Insert returns the inserted count, Update the updated
count, and Upsert the count of newly inserted documents. Ordinary single-entity
calls keep their ID or Boolean return values.

## Through `ILiteRepository`

A class that implements `ILiteRepository` and was written for 5.0.21 compiles and
loads without a change.

- On .NET 8 and later the six overloads are default interface members that forward
  to the `IEnumerable<T>` methods. A call through the interface works as on the class.
- The `netstandard2.0` build (.NET Framework, .NET 6 and 7) cannot have default
  interface members, and an extension method never wins over the applicable
  `Insert<T>(T entity)`. There the interface has no such overloads: passing an array
  or list through an `ILiteRepository` variable selects the single-entity method and
  throws, as in 5.0.21. Declare the variable as `LiteRepository`, or name the element
  type: `repo.Insert<Item>(items)`.

`SingleOrDefaultById<T>` is a method of `LiteRepository` and an extension method on
`ILiteRepository`, on every target.

For other collection types, use an explicit element type, such as
`repo.Insert<Item>(items)`, or pass a variable typed as `IEnumerable<Item>`.
Existing binaries continue to target their original overload and should be
recompiled rather than relying on a runtime change in generic inference.
