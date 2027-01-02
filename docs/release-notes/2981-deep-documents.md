## Deeply nested documents no longer end the process

- **A document can now hold at most 256 nested documents and arrays, itself included.** 5.x had no limit, and 6.0
  prereleases stored deeper documents that they could not read again. Insert, update and upsert refuse them with error
  201 (`DOCUMENT_MAX_DEPTH`) before anything is written, and `BsonSerializer.Deserialize` with error 999. Files of 5.x that
  hold such documents open, and the documents can be read and deleted, but not written back at the same depth.
- Mapping, comparing, hashing and pretty-printing nested documents and parsing nested JSON end with error 201 when the stack
  of the thread runs low, instead of ending the process. With less than about 450 KB of stack this can happen below 256
  levels; use a thread with a larger stack for such documents. An operation that starts with less than about 100 KB of
  free stack is not protected.
- A rebuild that runs out of stack fails and keeps the file. Run it again on a thread with a larger stack.
