using System;
using System.IO;
using System.Runtime.InteropServices;
using LiteDB.Client.Shared;

namespace LiteDB.Tests
{
    /// <summary>
    /// A path for a test database, alone in its own temporary directory. The engine creates more files beside the
    /// database (log, -shm, -lock, backups, admission locks), so disposing removes the whole directory.
    /// </summary>
    public class TempFile : IDisposable
    {
        private readonly string _directory;

        /// <summary>Removes the directory. A test replaces it to make the cleanup fail.</summary>
        internal Action<string> DeleteDirectory = WindowsFileRelease.DeleteDirectory;

        public string Filename { get; private set; }

        public TempFile()
        {
            _directory = Path.Combine(DatabaseFileIdentity.CanonicalPath(Path.GetTempPath()),
                "litedb-" + Guid.NewGuid().ToString("n"));
            Directory.CreateDirectory(_directory);
            this.Filename = Path.Combine(_directory, "test.db");
        }

        public TempFile(string original) : this()
        {
            try
            {
                File.Copy(original, this.Filename);
            }
            catch
            {
                // The caller gets no instance to dispose.
                this.Dispose();
                throw;
            }
        }

        #region Dispose

        public static implicit operator String(TempFile value)
        {
            return value.Filename;
        }

        private bool _disposed;

        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        ~TempFile()
        {
            Dispose(false);
        }

        protected virtual void Dispose(bool disposing)
        {
            if (_disposed)
                return;

            _disposed = true;

            // A constructor that threw before it created the directory leaves nothing to delete.
            if (_directory == null)
                return;

            // Asked here, because inside the catch below the answer is always yes.
            var failing = ExceptionInFlight();
            try
            {
                if (disposing)
                {
                    LiteDatabase.ReleaseIdle(this.Filename);
                    this.DeleteDirectory(_directory);
                }
                else
                {
                    Directory.Delete(_directory, true);
                }
            }
            catch (DirectoryNotFoundException)
            {
                // The test removed it.
            }
            catch (Exception error)
            {
                // Windows refuses while a handle is still open. That fails a passing test, because the handle
                // leaked. It must not replace the exception of a test that is already failing, and an exception
                // on the finalizer thread would end the whole test process.
                if (disposing && !failing) throw;
                Console.Error.WriteLine("Test files stay in " + _directory + ": " + error.Message);
            }
        }

        /// <summary>Whether this thread is unwinding, so that Dispose runs because its using block failed.</summary>
        private static bool ExceptionInFlight()
        {
            try
            {
                return Marshal.GetExceptionPointers() != IntPtr.Zero;
            }
            catch (PlatformNotSupportedException)
            {
                // Native AOT cannot tell. Rather lose this error than the one of the test.
                return true;
            }
        }

        #endregion

        public long Size => new FileInfo(this.Filename).Length;

        public static byte[] ReadAllBytesShared(string filename)
        {
            using var input = new FileStream(filename, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var output = new MemoryStream();
            input.CopyTo(output);
            return output.ToArray();
        }

        public string ReadAsText() => File.ReadAllText(this.Filename);

        public override string ToString() => this.Filename;
    }
}
