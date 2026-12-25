using System.IO;

namespace LiteDB.Engine
{
    public partial class EngineSettings
    {
        /// <summary>
        /// The one definition of an empty WAL file for Shared mode: its logical length is 0.
        /// The file is absent, zero bytes long, or encrypted and no longer than its preamble
        /// (an emptied encrypted log keeps that page). Reads the directory entry, and with a password the
        /// first page of a log that is shorter than two pages.
        /// </summary>
        internal bool SharedLogIsEmpty()
        {
            try { return this.CreateLogFactory().GetLength() == 0; }
            catch (FileNotFoundException) { return true; }
            catch (DirectoryNotFoundException) { return true; }
        }

        /// <summary>
        /// A name can fit for the data file and be too long for its log. Then only the first write would fail, and stop
        /// the engine, so a new database with such a name is refused before anything is written.
        /// </summary>
        internal void RequireLogName()
        {
            if (this.LogIsVolatile || this.LogStream != null || this.ReadOnly) return;
            try { File.GetAttributes(FileHelper.GetLogFile(this.Filename)); }
            catch (PathTooLongException ex)
            {
                throw new PathTooLongException("The database '" + this.Filename + "' cannot be created: the name of its log file is too long.", ex);
            }
            // .NET Framework: Windows does not find a path of 260 characters or more, though its directory is there.
            catch (DirectoryNotFoundException ex) when (Directory.Exists(Path.GetDirectoryName(Path.GetFullPath(this.Filename))))
            {
                throw new PathTooLongException("The database '" + this.Filename + "' cannot be created: the path of its log file is too long.", ex);
            }
            catch (IOException) { } // no log yet
            catch (System.UnauthorizedAccessException) { } // the open reports it
        }

        /// <summary>
        /// The log is in memory (or in a temporary file) and goes with the engine: a stream database without
        /// a log stream, and a memory or temporary one. The data must never depend on it. Matches
        /// <see cref="CreateLogFactory"/>.
        /// </summary>
        internal bool LogIsVolatile => this.LogStream == null &&
            (string.IsNullOrEmpty(this.Filename) || this.Filename == ":memory:" || this.Filename == ":temp:");
    }
}
