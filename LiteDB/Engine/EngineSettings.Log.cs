using System.IO;

namespace LiteDB.Engine
{
    public partial class EngineSettings
    {
        /// <summary>
        /// The one definition of an empty WAL file for Shared mode: its logical length is 0.
        /// The file is absent, zero bytes long, or encrypted and no longer than its preamble
        /// (an emptied encrypted log keeps that page). Reads the directory entry only, except
        /// for a short encrypted file.
        /// </summary>
        internal bool SharedLogIsEmpty()
        {
            try { return this.CreateLogFactory().GetLength() == 0; }
            catch (FileNotFoundException) { return true; }
            catch (DirectoryNotFoundException) { return true; }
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
