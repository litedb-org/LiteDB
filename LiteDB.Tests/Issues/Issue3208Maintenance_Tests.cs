using System;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Client.Direct;
using Xunit;

namespace LiteDB.Tests.Issues
{
    /// <summary>
    /// Checkpoint and Rebuild need the file for themselves. A database that was disposed meanwhile may not
    /// take the last reference, which is another database's, for its own.
    /// </summary>
    [Collection("DirectProcessHost")]
    public class Issue3208Maintenance_Tests : IDisposable
    {
        private readonly TempFile _file = new TempFile();

        public void Dispose()
        {
#if DEBUG || TESTING
            DirectProcessHost.BeforeMaintenance = null;
#endif
            _file.Dispose();
        }

#if DEBUG || TESTING
        [Theory]
        [InlineData(false, true)]
        [InlineData(true, true)]
        [InlineData(false, false)]
        [InlineData(true, false)]
        public void Maintenance_of_a_disposed_database_is_refused(bool rebuild, bool survivor)
        {
            using var stays = survivor ? new LiteDatabase(_file.Filename) : null;
            var database = new LiteDatabase(_file.Filename);
            database.GetCollection("rows").Insert(Enumerable.Range(1, 100).Select(id => new BsonDocument { ["_id"] = id }));
            var overtaken = false;
            DirectProcessHost.BeforeMaintenance = filename =>
            {
                if (filename != _file.Filename) return;
                DirectProcessHost.BeforeMaintenance = null;
                overtaken = Task.Run(database.Dispose).Wait(TimeSpan.FromSeconds(30));
            };

            Action maintain = () => { if (rebuild) database.Rebuild(); else database.Checkpoint(); };

            maintain.Should().Throw<LiteException>().Which.ErrorCode.Should().Be(LiteException.ENGINE_DISPOSED);
            overtaken.Should().BeTrue();
            if (survivor)
            {
                stays.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 1000 });
                stays.GetCollection("rows").Count().Should().Be(101);
                stays.Rebuild();
                stays.Dispose();
            }
            using var cold = new LiteDatabase(_file.Filename);
            cold.GetCollection("rows").Count().Should().Be(survivor ? 101 : 100);
        }
#endif
    }
}
