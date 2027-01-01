## FileStorage OpenWrite serializes a file record once

`FileStorage.OpenWrite` no longer runs a registered `LiteFileInfo` serializer a second time when metadata is deep or large enough to need a preflight check. The validated record is reused when the stream is closed, and the written length, chunk count and upload date are applied to that document. A serializer that changes metadata in place therefore runs once for the write, and a replacement whose first serialized record fits the size and depth limits is stored from that same record.
