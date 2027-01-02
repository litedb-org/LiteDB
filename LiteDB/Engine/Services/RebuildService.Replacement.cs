using System.Linq;
using LiteDB.Utils;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    internal partial class RebuildService
    {
        /// <summary>
        /// Read everything the file reader can recover into a new, checkpointed database file.
        /// </summary>
        private void BuildReplacement(string tempFilename, RebuildOptions options, Collation currentCollation)
        {
            var compactStorage = options.CompactStorage ?? _settings.CompactStorage;

            // Every attempt reports what it finds. The caller can also retry a failed rebuild with the same options.
            options.Errors.Clear();
            foreach (var lost in options.LostIndexes?.Values ?? Enumerable.Empty<FileReaderError>()) options.Errors.Add(lost);

            using (var reader = _fileVersion == 7 ?
                new FileReaderV7(_settings) :
                (IFileReader)new FileReaderV8(_settings, options.Errors)
                {
                    Collation = options.Collation ?? currentCollation ?? Collation.Default,
                    SourceCollation = currentCollation ?? Collation.Default
                })
            {
                // open file reader and ready to import to new temp engine instance
                reader.Open();

                // Unix: the replacement and its log have the rights of the data file before they hold any data.
                LiteDB.Client.Shared.DatabaseFileRights.Create(tempFilename, _settings.Filename);

                // open new engine to recive all data readed from FileReader
                using (var engine = new LiteEngine(new EngineSettings
                {
                    Filename = tempFilename,
                    RebuildCandidate = true,
                    // The candidate is on the database's storage and takes its admission route, also the opt-in (D-23).
                    Admission = _settings.Admission,
                    CompactStorage = compactStorage,
                    Collation = options.Collation ?? currentCollation,
                    Password = options.ResolvePassword(_settings.Password),
                }))
                {
                    // copy all database to new Log file with NO checkpoint during all rebuild
                    engine.Pragma(Pragmas.CHECKPOINT, 0);

                    // rebuild all content from reader into new engine
                    engine.RebuildContent(reader, _fileVersion == 7 ? null : options.Errors, _fileVersion == 7 ? null : options.LostIndexes);

                    var pragmas = reader.GetPragmas();

                    // insert error report
                    if (options.IncludeErrorReport && options.Errors.Count > 0)
                    {
                        InsertErrorReport(engine, options);
                    }

                    // update pragmas
                    engine.Pragma(Pragmas.CHECKPOINT, pragmas[Pragmas.CHECKPOINT]);
                    engine.Pragma(Pragmas.TIMEOUT, pragmas[Pragmas.TIMEOUT]);
                    engine.RestoreLimitSize(pragmas[Pragmas.LIMIT_SIZE]);
                    engine.Pragma(Pragmas.UTC_DATE, pragmas[Pragmas.UTC_DATE]);
                    engine.Pragma(Pragmas.USER_VERSION, pragmas[Pragmas.USER_VERSION]);

                    // after rebuild, copy log bytes into data file
                    engine.Checkpoint();
                }
            }

        }

        /// <summary>
        /// The report must not cost the documents, for example when the list of collections has no space for one more.
        /// </summary>
        private static void InsertErrorReport(LiteEngine engine, RebuildOptions options)
        {
            // A collection of this name can have other ids already
            foreach (var autoId in new[] { BsonAutoId.Int32, BsonAutoId.ObjectId })
            {
                try
                {
                    engine.Insert("_rebuild_errors", options.GetErrorReport(), autoId);
                    return;
                }
                catch (LiteException ex) when (ex.ErrorCode != LiteException.INVALID_DATAFILE_STATE)
                {
                    LOG($"the report of the rebuild was not stored: {ex.Message}", "ERROR");
                }
            }

            EngineDiagnostics.Warn($"The rebuild could not store its {options.Errors.Count} reports in the collection _rebuild_errors. " +
                "The original file is kept as the backup.");
        }
    }
}
