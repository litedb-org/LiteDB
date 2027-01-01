## v4 files with names that v5 refuses can be upgraded

Collections such as `my-data` or `2019`, and indexes whose names become equal, no longer stop `Upgrade=true`. They get a
new name, which `_rebuild_errors` reports. An index on a v4 field with a dash (`first-name`) keeps its meaning. Before, it
became the subtraction `first - name`. Your program must then write `$.["first-name"]` as well, also in `EnsureIndex`,
which otherwise fails. See [names in a v4 upgrade](../v4-upgrade-names.md).

## Dates keep their value in upgrades and rebuilds
