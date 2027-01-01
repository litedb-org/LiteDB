# Legacy file validation and recovery

## Released-file corpus

`scripts/test-release-compatibility.py` consumes the immutable artifacts revision
in `tools/ReleaseCompatibility/artifacts-revision.txt`. It verifies the manifest
against `artifacts-manifest.sha256` in the same directory, and the archives and
databases against the manifest, before opening disposable copies. It also checks that
`tools/ReleaseCompatibility/Corpus.cs` and the generator match the hashes recorded
in the corpus manifest, so the expected documents are the ones the writers used.
CI runs it for every PR on Linux/ICU and Windows/NLS; full runs add Windows/ICU and
macOS/ICU. The manifest must contain exactly one plain and one encrypted database
for all 22 stable v5 and six stable v4 packages.

Each database contains 1,024 documents across integer, Guid, ObjectId and string
primary-key collections. The corpus includes integer extrema, long values,
double/decimal values, booleans, nulls, UTC timestamps, Unicode, binary blobs up to
20 KB, nested and empty documents/arrays, secondary unique indexes, arrays and
computed indexes (v5). Tests compare every payload, sample primary/secondary seeks
against scans, verify sorted traversal and array membership, append a document to
each existing collection, roll back an extra insert, and reopen twice (including
read-only). V5 read-only inspection preserves bytes; v4 read-only rejection also
preserves bytes before the separate writable upgrade.
This is a clean-file corpus, not exhaustive compatibility coverage for every
historical WAL, interrupted operation or stale index layout. Those states need
their own focused migration and recovery regressions.

`tools/ReleaseCompatibility/pending-activation.json` lists fixtures whose checks
fail until a named engine fix lands, with the owner and reason for each. They stay
in the inventory and hash checks. The script still runs them and requires the
recorded diagnostic and unchanged source bytes; when one passes, the script fails
until its entry is removed. Currently the v5.0.0 to v5.0.5 files are pending: those
writers stored `LIMIT_SIZE` in header bytes 92..95, which the current engine reads
as a collation stamp.

Generate a new corpus on Linux with Docker using
`python3 scripts/generate-release-corpus.py <artifacts-repo>/compatibility/released`.
The generator uses original NuGet packages in a pinned .NET Core 3.1 runtime image,
verifies scans and every payload using the writer, and records package/assembly
hashes. Early v5 writers do not produce healthy indexes on .NET 8, so the historical
writer runtime is part of the fixture provenance. The current reader uses .NET 8.
Commit the output to LiteDB-Artifacts, then pin the new revision in
`artifacts-revision.txt` and the SHA-256 of its `manifest.json` in
`artifacts-manifest.sha256`; the database files never enter this repository.

The exact generator of the pinned released corpus is preserved at
`tools/ReleaseCompatibility/provenance/generate-release-corpus.py`. The verifier
requires the manifest producer hash to match that snapshot or the current generator;
operational timeout fixes to the current tool do not rewrite historical provenance.
The producer, verifier, helper, and `Corpus.cs` are checked out with LF endings by
the repository attributes. The verifier rejects CRLF source bytes with an actionable
error instead of normalizing them, because the producer records raw source bytes in
the manifest. Before generating a corpus, confirm the checkout with
`git check-attr eol -- scripts/generate-release-corpus.py scripts/test-release-compatibility.py tools/ReleaseCompatibility/provenance/generate-release-corpus.py tools/ReleaseCompatibility/Corpus.cs`.

## Upgrading damaged v3/v4 files

`Upgrade=true` copies a v3/v4 file (file version 7) into a new file and keeps the
source as `<name>-backup`, byte for byte, or as `<name>-backup-1`
and so on, with the first number that is free, if older backups are there. Broken page links, lost pages and
unreadable documents do not stop the copy. After an upgrade, check the
`_rebuild_errors` collection. Unless the source had a collection of this name, whose rows
are kept, it exists only if there is something to report: a
document that was not copied, an index that was not created, or damage that lost
nothing. If fewer documents of a collection were read than v4 counted, a row
gives both numbers. For a document that lost both its data page and its index
entry, these numbers are the only sign.

- v7 pages do not name their collection, and v4 never checks a page. The reader
  therefore uses what two places of the file confirm: a document must have the
  `_id` of its index entry, and a link counts if its target links back. An
  unconfirmed index link is followed only if all collection pages are readable and
  no other index claims the target. Without these rules a damaged link could move
  documents into another collection.
- If one value in the frame of a page is damaged (its type, its number of items, or
  the length of one item), the rest of the page or the length of the document shows
  the right value. The value is repaired in memory and a row says so. Pages at a
  wrong place are found by the number in their header, for example if two pages were
  exchanged or a part of the file was moved, and a row says so.
- If a page is an exact copy of another one, its own content is lost, and a row says
  so. If it names another page and differs from it, it can be an old copy of that
  page or only have a wrong number. It is read where an index confirms it, and a row
  names both pages.
- Extend chains are read up to the length that the document declares. A repeated,
  missing, foreign or incomplete page ends the document, not the upgrade. If a link
  to the next page is damaged, the only page that names this one as the page before
  it is used. If the link of a data block is damaged, the document is found by its
  `_id` among those that no data block leads to. A row says so in both cases.
- If an index entry does not find its document, the places are searched to which the entries of other
  documents of the collection lead by mistake. A document there that has the missing `_id` is
  copied, and a row names both places.
- If the link of an index entry leads behind the end of the file, its upper 12 bits are ignored, as v4
  did. The document there is used like that of an intact link, so its `_id` is
  compared with the entry, and a row names it.
- If the `_id` index does not lead to all documents that the collection page
  counts, the other indexes of the collection are read too, and then the documents
  without an entry on data pages that certainly belong to the collection. A row names
  the documents that only another index has, because v4 can have stopped while it
  deleted them.
- If the start of a data, index or collection page is damaged, what follows is still read.
  A row names the page. If the name of a collection is lost there, so is the number
  of its documents, and a row says that too.
- An extend page whose links to both sides are wrong is not used, because v4 can have
  used the page again for another document.
- A collection whose header entry is damaged is found by its page. If two parts
  of the file disagree and nothing decides which one is right, the document is
  copied and a row says what is doubtful, or it is not copied and a row says so.
- At the end, all data pages are read once. Each document that no index led to is
  reported with its address, and its `_id` if it can be read. It is not copied,
  because its collection is not certain. Restore it from the backup. Extend pages
  that no data block leads to are listed as well.
- v4 writes in place and keeps the original pages behind the last page until the
  write is complete. If the header still has the recovery flag, the reader uses
  these originals, as v4 does on its next open. It also uses them if the write stopped
  before it got to the header, which v4 does not notice. In this case a row names the
  pages, because an original can be too old if an earlier write was interrupted as well.
  A row also says if some of the originals are damaged or missing. If the copy of the
  header is damaged, nothing tells whether the write is complete. Then the pages are read
  as they are, and a row names those that differ from their originals.

Some losses cannot be avoided:

- If the first sector of a collection page is lost, the indexes in it are lost too. If the whole page is
  lost, or almost all of its list of indexes, its documents are often only listed, because nothing else
  tells where the lists of its indexes start.
- A data page whose type became by chance that of an extend page, with a possible count, is read as one.
  Its documents are listed, not copied.
- v4 tells field names apart that differ only in case, and v5 does not. One of the
  two fields is kept, and a row counts these documents. The `_id` in exactly this
  spelling is always kept.
- If a page of the `_id` index is destroyed, and the collection has no other index,
  its documents are copied only if their data page has another document of the
  collection whose index entry is still readable. The others are listed with their
  address. The same is true for the whole collection if both ends of the index are lost.
- If a part of a data or index page is damaged, the entries behind it are still read if
  their links or lengths prove them, but the damaged ones are lost. In an encrypted file, one changed bit makes 16 bytes
  unreadable and changes one bit of the next 16, so it can damage two of them. An extend
  page without its header loses its document. If a document is alone on its data page, and the
  link of its only index entry is damaged, it is listed, not copied. Two exchanged sectors in an index page can lose a
  small collection that has only the `_id` index, and a zeroed sector the last entry of its page.
- If the type and the number of items of a data page are damaged together with one of its
  documents, the documents in front of the damaged one can be lost, with rows.
- If the first part of a page was replaced by that of a page of another type, the rest is
  not always recognized. Then its documents are listed, or a row says that they are missing.
- An index on an expression that v4 did not have, or that could take unlimited time
  or memory, is not created, and a row names it. This includes `JSON`, `JOIN` with
  separators that are not short texts, `ITEMS` unless it is the whole expression or
  directly inside a function such as `MAX`, widths in `LPAD` or `RPAD` that are
  not numbers, a `FORMAT` whose format is not a fixed text, widths and numbers in formats that give 1000 or more together, filters with a path from the root (`$`), `*`
  as a value, more than 3 arrays or documents inside each other, more than 10 paths, and
  the operators `&&` and `||`. The same applies if a file has very many different expressions
  with many operators. Create such an index again in the syntax of this version,
  with small limits if it could need much time or memory.
- An index of v3 on a field whose name has a space or an operator, such as
  `First Name`, is reported and not created. An index of v3 on a field inside the documents
  of an array, such as `items.name`, found them, and in this version it does not. Create it
  again as `$.items[*].name`.
- The name of an index keeps only the letters a to z and digits. An index of whose name nothing
  stays, or whose name then starts with a digit or is that of another index of the collection, is
  not created, and a row names it. So is an index whose entry in the collection page cannot
  be read completely.
- An index on a field whose name is a number or starts with a digit or `-`, or that is only `$`, such as `$.2020`, is
  not created, and a row names it, because this version reads such a path in another way. One changed bit
  in a name can have the same result. Create the index again as `$.["2020"]`.
- A document with more than 100,000 nested documents and arrays is reported, not copied. v4
  itself could only write one on a thread with a very large stack.
- If the header is an old copy, the collections created later are not read, because an
  interrupted write looks the same. A row names each of them.
- If v4 stopped while it wrote, and the first originals behind the last page are empty,
  they look like new pages that it had not written yet. Two pages that were exchanged in
  such a file are found only if both are in front of the old end.
- One changed bit in the number of writes in the header, together with a write that
  stopped before it got to the header, can look like a complete write.
- v7 has no checksums. Changed bytes inside a document that is still valid, or in the
  name, the field or the unique mark of an index, cannot be found. The same is true if
  only the case of a letter changes in a field name inside an `_id`. Neither can the
  upgrade find two exchanged links of the same kind. A unique index with a changed field
  can get the same key for all documents, and then the upgrade fails as described below.

These cases still fail the upgrade. The source is then unchanged, the temporary
file is removed, and the upgrade can be repeated. Only an I/O error while the finished file
is put in the place of the source can leave more behind: then keep all files with this name,
above all the backup. If the temporary file or its
log file cannot be deleted after a failed upgrade, they stay as well, and can be deleted.

- an unreadable header, a wrong password, or an I/O error;
- an encrypted file without any page that the password can decrypt, because the salt in its header is damaged;
- a `<name>-journal` file of LiteDB v3 next to the database. v3 did not finish a
  write, and only v3 can undo it: open the database once with v3. If the database was used
  after the date of the journal, move the journal to another folder instead. Another file with
  this name, such as a database, is ignored, but one that cannot be opened stops the upgrade;
- an intact document larger than the limit of v5 (about 16.7 MB; v4 has
  no limit);
- a collection name that v5 refuses, and duplicate keys in a unique index. Keys that are different
  in v4 can be equal in this version, such as `a` and `A`, or two large numbers of different types.
  One changed byte in an `_id` that is an array can have the same effect, because v4 treats all arrays
  as equal and the index entry does not show the damage.
- a key of an index that is longer than this version allows (1023 bytes).

See [Issue2826_Tests](../LiteDB.Tests/Issues/Issue2826_Tests.cs) and the other
`Issue2826` tests next to it.
