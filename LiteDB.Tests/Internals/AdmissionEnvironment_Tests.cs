using System;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Internals
{
    /// <summary>
    /// Sentinel for the CI session that reruns the Direct host suites on forced unqualified storage under the opt-in
    /// (D-23): with LITEDB_TEST_STORAGE_CLASS=network and LITEDB_TEST_ADMISSION=unsafe-shared-storage every file must
    /// really open without native admission, through the process host, so a broken hook cannot leave the session
    /// testing native admission. Without the variables a file opens with native admission.
    /// </summary>
    public class AdmissionEnvironment_Tests : IDisposable
    {
        private readonly string _directory = Path.Combine(Path.GetTempPath(), "litedb-admission-env-" + Guid.NewGuid().ToString("N"));

        public AdmissionEnvironment_Tests() => Directory.CreateDirectory(_directory);

        public void Dispose()
        {
            try { Directory.Delete(_directory, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        [Fact]
        public void File_databases_follow_the_test_environment()
        {
            var forced = Environment.GetEnvironmentVariable("LITEDB_TEST_STORAGE_CLASS");
            if (forced != null)
                Environment.GetEnvironmentVariable("LITEDB_TEST_ADMISSION").Should().Be("unsafe-shared-storage",
                    "a job that forces unqualified storage must also opt in, or every open is refused");
            var filename = Path.Combine(_directory, "test.db");
            using var first = new LiteDatabase(filename);
            using var second = new LiteDatabase(filename);
            first.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });
            Assert.NotNull(second.GetCollection("docs").FindById(1)); // one host core either way
            var info = first.GetCollection("$database").FindAll().Single();
            if (forced == null)
            {
                info["nativeAdmission"].AsString.Should().Be("on");
                return;
            }
            info["nativeAdmission"].AsString.Should().Be("off");
            info["nativeAdmissionOff"].AsString.Should().StartWith("unsafe-shared-storage: " + forced + " storage");
        }
    }
}
