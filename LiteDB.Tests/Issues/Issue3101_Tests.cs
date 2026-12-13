using System;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Tests.Utils;
using Xunit;

namespace LiteDB.Tests.Issues
{
    public class Issue3101_Tests
    {
        [Fact]
        public void ForUpdate_Reader_Disposed_On_Another_Thread_Releases_Write_Lock()
        {
            using var file = new TempFile();
            using var db = new LiteDatabase(file.Filename);
            db.Timeout = TimeSpan.FromSeconds(2);
            db.GetCollection("c").Insert(new BsonDocument { ["_id"] = 1 });

            IBsonDataReader reader = null;
            Exception workerFailure = null;
            var opener = new Thread(() => workerFailure = Record.Exception(() =>
            {
                reader = db.Execute("SELECT $ FROM c FOR UPDATE");
                reader.Read().Should().BeTrue();
            })) { IsBackground = true };
            opener.Start();
            opener.Join(TimeSpan.FromSeconds(10)).Should().BeTrue();
            if (workerFailure != null) ExceptionDispatchInfo.Capture(workerFailure).Throw();

            reader.Dispose();

            db.GetCollection("c").Insert(new BsonDocument { ["_id"] = 2 });
            Task.Run(() => db.GetCollection("c").Insert(new BsonDocument { ["_id"] = 3 })).Wait();

            db.GetCollection("c").Count().Should().Be(3);
        }
    }
}
