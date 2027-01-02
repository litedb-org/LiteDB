using System.IO;
using LiteDB.Client.Shared;

namespace LiteDB.Engine
{
    internal partial class FileStreamFactory
    {
        internal string Filename => _filename;

        /// <summary>The identity of the file that this stream of the engine has open, or null if it cannot be told.</summary>
        internal string ReadIdentity(Stream stream)
        {
            if (stream is ChecksummedWalStream log) stream = log.RawStream;
            if (stream is AesStream encrypted) stream = encrypted.Stored;
            if (!(stream is FileStream file) || !DatabaseFileIdentity.SupportedFor(_filename)) return null;
            return DatabaseFileIdentity.Read(file.SafeFileHandle, singleLink: false);
        }

        /// <summary>Whether the file at the path is still the one with this identity.</summary>
        internal bool IsAtPath(string identity) => DatabaseFileIdentity.At(_filename) == identity;
    }
}
