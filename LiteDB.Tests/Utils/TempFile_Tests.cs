using System;
using System.IO;
using System.Reflection;
#if !NET5_0_OR_GREATER
using System.Runtime.Serialization;
#endif
using Xunit;

namespace LiteDB.Tests.Utils
{
    public class TempFile_Tests
    {
        /// <summary>
        /// A TempFile whose constructor threw (here: copying a missing original) is still finalized. Its
        /// finalizer must not throw: an exception on the finalizer thread ends the whole test process.
        /// </summary>
        [Fact]
        public void Finalizing_a_temp_file_whose_constructor_failed_does_not_throw()
        {
            var missing = Path.Combine(Path.GetTempPath(), "litedb-missing-" + Guid.NewGuid().ToString("n") + ".db");
            Assert.ThrowsAny<IOException>(() => new TempFile(missing));

            // The same state, finalized deterministically: an instance whose Filename was never assigned.
#if NET5_0_OR_GREATER
            var unconstructed = (TempFile)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(TempFile));
#else
            var unconstructed = (TempFile)FormatterServices.GetUninitializedObject(typeof(TempFile));
#endif
            GC.SuppressFinalize(unconstructed);
            RunFinalizerPath(unconstructed);

            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        [Fact]
        public void Finalizing_a_temp_file_that_is_still_open_does_not_throw()
        {
            var file = new TempFile();
            GC.SuppressFinalize(file);
            using (var held = new FileStream(file.Filename, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
            {
                // Windows refuses the delete while the stream is open; POSIX unlinks the file.
                RunFinalizerPath(file);
            }
            // Windows: the finalizer left the file behind.
            if (Directory.Exists(Path.GetDirectoryName(file.Filename)))
                Directory.Delete(Path.GetDirectoryName(file.Filename), true);
        }

        [Fact]
        public void Dispose_deletes_the_file()
        {
            var file = new TempFile();
            File.WriteAllText(file.Filename, "x");

            file.Dispose();

            Assert.False(File.Exists(file.Filename));
        }

        /// <summary>The engine creates log, -shm, -lock and backup files beside the database. All of them have to go.</summary>
        [Theory]
        [InlineData("connection=direct")]
        [InlineData("connection=shared")]
        [InlineData("connection=shared;shared one file=false")]
        public void Dispose_deletes_every_file_the_engine_created(string connection)
        {
            string directory;
            using (var file = new TempFile())
            {
                directory = Path.GetDirectoryName(file.Filename);
                using (var db = new LiteDatabase(new ConnectionString(connection) { Filename = file.Filename }))
                {
                    db.GetCollection("c").Insert(new BsonDocument { ["_id"] = 1 });
                    db.Rebuild();
                }
                Assert.NotEmpty(Directory.GetFiles(directory, "test-backup*"));
            }

            Assert.False(Directory.Exists(directory));
        }

        [Fact]
        public void Dispose_deletes_the_files_of_a_failing_test()
        {
            string directory = null;
            var failure = Record.Exception((Action)(() =>
            {
                using (var file = new TempFile())
                {
                    directory = Path.GetDirectoryName(file.Filename);
                    File.WriteAllText(file.Filename, "x");
                    File.WriteAllText(file.Filename + "-shm", "x");
                    throw new InvalidOperationException("the test failed");
                }
            }));

            Assert.IsType<InvalidOperationException>(failure);
            Assert.False(Directory.Exists(directory));
        }

        /// <summary>
        /// A file that stays (Windows: a leaked handle) fails a passing test, but never replaces the error of a
        /// test that failed already. Native AOT cannot tell the two apart and only reports the file.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_failing_cleanup_never_hides_the_error_of_the_test(bool testFails)
        {
            var file = new TempFile { DeleteDirectory = path => throw new IOException("still open") };
            try
            {
                var failure = Record.Exception(() =>
                {
                    using (file)
                    {
                        if (testFails) throw new InvalidOperationException("the test failed");
                    }
                });

                if (testFails) Assert.IsType<InvalidOperationException>(failure);
#if NET5_0_OR_GREATER
                else if (!System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported) Assert.Null(failure);
#endif
                else Assert.IsType<IOException>(failure);
            }
            finally
            {
                Directory.Delete(Path.GetDirectoryName(file.Filename), true);
            }
        }

        private static void RunFinalizerPath(TempFile file)
        {
            var dispose = typeof(TempFile).GetMethod("Dispose", BindingFlags.Instance | BindingFlags.NonPublic, null,
                new[] { typeof(bool) }, null);
            dispose.Invoke(file, new object[] { false });
        }
    }
}
