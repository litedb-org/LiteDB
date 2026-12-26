# Notes for the next release

A pull request that needs a release note adds a file here, named after its issue
and topic, such as `3240-dates-in-rebuilds.md`. It holds one `##` section, written
for users as in [release-notes.md](../release-notes.md). Pull requests then do not
change the same lines and do not have to be merged again after each other.

Change `release-notes.md` itself only to correct a section that is already there.
When a release is prepared, move the sections into it, adjust their relative links
(`../x.md` becomes `x.md`), and delete their files.
