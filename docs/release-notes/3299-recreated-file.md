## Files deleted and stored again

A reader of a stored file could return the beginning of a deleted file with the rest of the file that was stored again under
the same ID, name and length, if both happened within one tick of the clock (1 ms, about 15 ms with .NET Framework on
Windows). The upload dates of two such files now always differ within a process, so the reader gets the usual error that
the file changed. An upload date can therefore be some milliseconds ahead of the clock.
