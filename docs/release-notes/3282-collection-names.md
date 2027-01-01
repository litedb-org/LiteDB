## Many new collections in one transaction

All collection names share about 8,000 bytes of the file header. A transaction that created more collections than
fit there failed in `Commit` with an internal error such as `IndexOutOfRangeException`, and the database had to be
opened again. In 5.0.21 the engine went on instead, and later writes could be lost. The first collection that does
not fit is now refused with "There is no space in header this collection name", which rolls the transaction back,
and the database stays open.

The names that other open transactions will add count too. A collection can therefore be refused while such a
transaction is open, and fit after it was rolled back. The same applies to `RenameCollection` with a longer name.
