using System;
using System.Linq;
using System.Reflection;
using FluentAssertions;
using Xunit;

namespace LiteDB.Tests.Engine
{
    public class AssemblyIdentity_Tests
    {
        private static readonly Assembly Library = typeof(LiteDatabase).Assembly;

        /// <summary>.NET Framework binds signed applications and libraries compiled against 5.x by this token.</summary>
        [Fact]
        public void The_library_has_the_strong_name_of_LiteDB_5()
        {
            string.Concat(Library.GetName().GetPublicKeyToken().Select(x => x.ToString("x2"))).Should().Be("4ee40123013c9f27");
        }

        [Fact]
        public void The_assembly_version_names_only_the_major_version_and_the_database_reports_the_full_one()
        {
            var assembly = Library.GetName().Version;
            var file = Version.Parse(Library.GetCustomAttribute<AssemblyFileVersionAttribute>().Version);
            using var db = new LiteDatabase(":memory:");

            assembly.Should().Be(new Version(file.Major, 0, 0, 0));
            db.GetCollection("$database").FindAll().Single()["engine"].AsString
                .Should().Be($"litedb-ce-v{file.Major}.{file.Minor}.{file.Build}");
        }
    }
}
