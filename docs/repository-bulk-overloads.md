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

A collection expression, `repo.Insert<Item>([a, b])`, compiles as it did against
5.0.21. It fits an array and a list equally well, so it has overloads of its own, which
take `RepositoryItems<T>`. The compiler creates that type; only the setup of a
[mock](#mocks) names it.

## Through `ILiteRepository`

A class that implements `ILiteRepository` and was written for 5.0.21 compiles and
loads without a change.

- On .NET 8 and later these overloads are default interface members that forward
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

## Mocks

On .NET 8 and later, code that passes an array, a `List<T>` or a collection expression
through `ILiteRepository` calls the overload for it. A Moq setup of the
`IEnumerable<T>` method does not see that call: a default mock returns 0 and `Verify`
fails, and a mock with `MockBehavior.Strict` throws `MockException`.

With a default mock, let the interface's own overloads run. They forward to the
`IEnumerable<T>` setup:

```csharp
var mock = new Mock<ILiteRepository> { CallBase = true };
```

A strict mock ignores `CallBase` for this. There, set up each overload that the code
calls. A setup of one of them does not cover the others:

```csharp
mock.Setup(x => x.Insert(It.IsAny<Item[]>(), It.IsAny<string>())).Returns(7);
mock.Setup(x => x.Insert(It.IsAny<List<Item>>(), It.IsAny<string>())).Returns(7);
// Collection expressions: repo.Insert<Item>([a, b])
mock.Setup(x => x.Insert(It.IsAny<RepositoryItems<Item>>(), It.IsAny<string>())).Returns(7);
```

NSubstitute, and tests that run on the `netstandard2.0` build, need no change.
