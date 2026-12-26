## `Query.And` combines whole conditions

`Query.And("a = 1 OR a = 2", "b = 1")` meant `a = 1 OR (a = 2 AND b = 1)`, so queries returned and
`DeleteMany` deleted documents that do not match the second condition. The same happened with the `OR` on
the right side and with three or more conditions. 5.0.21 has this fault too. Now an `OR` condition gets
parentheses inside an `AND`. Conditions that were already in parentheses, built with `Query.Or`, or passed
to separate `Where` calls were right before and do not change. `ToSQL` shows the same parentheses when a
query has several conditions.

- An index created on such a `Query.And` expression has the keys of the wrong condition. `EnsureIndex` now
  reports that the index exists with a different expression: drop the index and create it again.
- A bare field is no filter of its own, also inside an `AND`. `Query.And("a = 1 OR a = 2", "active")`, which
  returned wrong documents, is now refused like `Query.And("active", "b = 1")`. Write `active = true`.
- The `field` argument of helpers such as `Query.EQ` is still inserted as it was written. Put parentheses
  around an `OR` there.
