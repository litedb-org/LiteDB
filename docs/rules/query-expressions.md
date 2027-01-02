# Query expressions and caches

Use this for LINQ/SQL translation, binding, and reusable templates. Architecture
and differential-test setup: [shared query IR](../shared-query-ir.md).

## Translation and observable semantics

- LINQ and SQL share `BsonExpressionFactory`. LINQ bindings construct nodes
  directly, without tokenizing templates or parsing generated text. Preserve
  canonical `Source` and `ExactSource`: persisted indexes and delegate caches depend on them.
- Expression functions and operators return `BsonValue.Null` for "no value", never a CLR
  null: index maintenance and pipelines read the type of every result. The
  [CLR null sweep](../../LiteDB.Tests/Expressions/ExpressionClrNull_Tests.cs) calls
  them with sample values. Members that need an expression or a name (`MAP`, `FILTER`,
  `SORT`, paths, initializers) are listed there as excluded and need a row of their own.
- Propagate `IsVolatile` through every factory and binding. `IsImmutable` alone
  does not distinguish parameters from volatile functions. Preserve `IsANY`
  when copying predicates; generated delegate text cannot recover it reliably.
- LINQ MAP/FILTER includes selector immutability and source usage in its metadata.
  Explicit SQL MAP/FILTER retains its historical input-only metadata for those flags.
- Nested evaluators receive the caller's parameter document explicitly. Embed
  unbound nested templates in compiled delegates so caches cannot retain an old
  caller's parameters or large serialized values.
- A parameter without a value is an error, never null. `LiteEngine` checks all clauses with
  `BsonExpression.RequireParameters` before a transaction starts; a new entry point that runs a caller's expression
  must do so too. Only stored index expressions read null (`BsonExpression.IndexParameters`), because
  released versions wrote such keys: build them through `CollectionIndex.BsonExpr`. The planner must skip such an
  index (`CollectionIndex.ReadsParameters`), because the same text with a value is another expression.
- Preserve captured evaluation order, count, short circuits, conversion semantics,
  and reflection exception chains. Do not freeze `NOW()`/`GUID()` inside a closed
  CLR subtree or evaluate an unchosen throwing branch during binding.
- When classifying captures or adding resolvers, check the declaring contract and
  signature where they determine semantics: `Enumerable.Min` differs from
  `Math.Min`, and a hidden `ContainsKey` need not implement the dictionary contract.
  Test user-defined conversions, nullables, lambdas, and nested collection calls.
- Existing literal query helpers must keep self-contained `Source`/`ToSQL()`
  round trips, except for values with a vector, which has no literal and is passed
  as a parameter. Use the opt-in parameterized helpers when values require separate
  bindings; composition must not alias mutable operand parameter containers.

## Cache ownership and keys

Cache reusable structure, never current bound values. Bound calls must get current
parameters, independent mutable nodes/field sets, and no retained closures.

| Cache | Lifetime and admission |
| --- | --- |
| Automatic LINQ reuse | Mapper-local and bounded |
| Public text expressions | Process-wide; bounded by key count and length |
| SQL SELECT templates | Database-local; bounded by statement count and length; first use retains only a key, recurring use promotes an unbound template |

For LINQ shapes, include child counts for variable-arity arrays/initializers to
prevent sibling-layout collisions. If a runtime value changes IR structure or
`Source`, encode that distinction in the key or bypass caching. Validate publicly
mutable mapping metadata and selected-member/list precedence on every hit, not
merely whether a formerly selected member still exists. CLR evaluators read all
constants from the current shape and defer compilation until reuse.

For parsed expressions, capture templates only after parsing and EOF validation
succeed. Preserve explicitly null bindings. Tokenizer entry points must still
consume their input; disable parsed-template reuse when compilation caching is
disabled in tests.

For SELECT hits, copy every clause and bind current parameters. Cache no physical
plans, results, engine state, or caller parameter documents. `TextReader` keeps
its streaming parser path. Bound root projections preserve GROUP BY behavior
without relying on singleton identity or overwriting predicate parameters.
Built-in aggregate templates need separate bindings because GROUP BY writes its
key into the parameter document.

## Partial document reads

A reader may load only the root fields an expression names. `$` in `Fields` means the whole
document, not a field of that name: pass `FieldsToRead`, never `Fields`, to a document read.

The delegate cache is keyed by `ExactSource`. A delegate may only call functions of
expressions whose `ExactSource` is a part of its own, never one with the same text. An
expression copied from a compiled one, with or without parentheses added, therefore takes
over its function instead of being compiled again. The text of a rebuilt expression must
parse back to the same meaning and evaluation order: keep the parentheses of an `OR`
that moves below an `AND`.

`Source` is the public text and does not identify an expression. An operator or function
that converts a path into a sequence shows it as `path[*]`: `Tags ALL > 1` and
`Tags[*] ALL > 1` share a `Source`, but where `Tags` is no array only the first one tests
anything: the bytes of a binary value, or any other value itself. `ExactSource` keeps the
form that was written and parses back to the same expression (except for a few LINQ shapes
that the grammar cannot express, such as an index on a function result), so use it wherever text is a key, is stored or is parsed again (caches,
index definitions, query composition, vector queries, the coordinator, the conversion of
an expression to a string). A factory that builds `Source` from children must build
`ExactSource` too. Text can also depend on the operator around it: `RangeText` holds
`1 AND 2`, which is a range only inside `BETWEEN` and a logical `AND` on its own. LINQ
builds operands without the parentheses that a parser would need; `OperatorPrecedence`
tells the factory to write them into `ExactSource`. Code that joins the texts of whole
expressions with an operator, as `Query.And` does, must ask `BindsWeaker` for each of them.

## When delegates are compiled

Literal queries bring a new text with every value, and the planner answers most
of them from an index. Constants, and arrays and documents of constants, are never
compiled. Comparisons, `AND` and `OR` compile on their first execution; everything
else compiles when it is created. `$database.cache.compiledExpressions` therefore
counts only what was compiled.

- Pending compilation owns the tree, its context, the text and the delegate mode,
  never a `BsonExpression`: templates in caches share it, and a `BsonExpression`
  keeps one caller's parameters alive.
- It compiles its own tree and does not look the text up in the delegate cache
  again. An optimized predicate that calls its operand can share its text, and
  executing the delegate found there would recurse forever.
- An expression rebuilt from an existing one takes over its function. Compiling a
  wrapper under the same text makes the wrapper call itself.
- Remember only a successful compilation. Raise type errors while building the
  tree, not while compiling it, so the caller sees them at the same point.

## SQL aliases

Keep explicit `AS` aliases distinct from inferred projection names and explicitly
root-qualified member paths. Alias identity and duplicate handling must agree
with BSON's case-insensitive lookup. Carry parsed nodes/provenance instead of
reparsing generated projection text, which can lose quoted names and literals.
Compile referenced aliases and their nested expressions only as needed; inspect
embedded expression templates for volatility as well as the outer tree.

## Verification

Use `DirectTranslationScope` to prohibit tokenizer creation and bypass cached
delegates in differential tests. Exercise A/B/A values, structural collisions,
mapper mutation, concurrent callers, nested expressions, and weak-reference
collection of closures/large values while the cache owner remains alive.
Compare CLR execution where appropriate to avoid a shared-translator blind spot.
Measure production assemblies with [QueryIrBenchmarks](../../tools/QueryIrBenchmarks/README.md).
