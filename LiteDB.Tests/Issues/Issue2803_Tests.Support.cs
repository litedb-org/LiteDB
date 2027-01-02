using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Engine;

namespace LiteDB.Tests.Issues
{
    public partial class Issue2803_Tests
    {
        private const int Rows = 5;

        /// <summary>A failing write of the rollback. Counts how often a write was tried.</summary>
        private sealed class Fault
        {
            internal Fault(Exception error) => this.Error = error;

            internal Exception Error { get; }

            internal Action Before { get; set; }

            internal int Hits { get; private set; }

            internal void Hit(PageBuffer page)
            {
                this.Hits++;
                this.Before?.Invoke();
                throw this.Error;
            }
        }

        /// <summary>As .NET Framework's for a type that is not serializable: takes text, not exceptions.</summary>
        private sealed class TextOnly : ListDictionary, IDictionary
        {
            object IDictionary.this[object key]
            {
                get => base[key];
                set => base[key] = value is Exception ? throw new ArgumentException("not serializable") : value;
            }
        }

        private sealed class Mute : Exception
        {
            public override string ToString() => throw new NotSupportedException("no text");
        }

        /// <summary>An exception type of the caller that takes no data, or text only.</summary>
        private sealed class StubbornException : Exception
        {
            private readonly string _data;

            internal StubbornException(string data) : base("the caller's documents end here") => _data = data;

            private readonly TextOnly _texts = new TextOnly();

            public override IDictionary Data => _data == "text-only" ? _texts : _data == "null" ? null :
                _data == "throws" ? throw new NotSupportedException("no data") :
                new System.Collections.ObjectModel.ReadOnlyDictionary<object, object>(new Dictionary<object, object>());
        }

        private sealed class Database : IDisposable
        {
            private readonly TempFile _file = new TempFile();
            private readonly string _password;

            internal Database(string password) => _password = password;

            internal string Filename => _file.Filename;

            private string Log => FileHelper.GetLogFile(_file.Filename);

            internal EngineSettings Settings() => new EngineSettings { Filename = this.Filename, Password = _password };

            internal byte[] LogBytes() => File.Exists(this.Log) ? TempFile.ReadAllBytesShared(this.Log) : new byte[0];

            internal void Seed()
            {
                using var db = new LiteDatabase(new LiteEngine(this.Settings()));
                var rows = db.GetCollection("rows");
                rows.EnsureIndex("key", "$.key", unique: true);
                rows.Insert(Enumerable.Range(1, Rows).Select(id => Row(id)));
            }

            /// <summary>
            /// After recovery, and again after a checkpoint: exactly the acknowledged rows, by scan and by index,
            /// no trace of the failed statement, and a database that takes the same writes now.
            /// </summary>
            internal void Verify(params int[] inserted)
            {
                var expected = Enumerable.Range(1, Rows).Concat(inserted).Select(id => JsonSerializer.Serialize(Row(id))).ToArray();
                for (var pass = 0; pass < 2; pass++)
                {
                    using var db = new LiteDatabase(new LiteEngine(this.Settings()));
                    var rows = db.GetCollection("rows");
                    rows.Query().OrderBy("_id").ToArray().Select(x => JsonSerializer.Serialize(x)).Should().Equal(expected);
                    rows.Query().Where("$.key > 0").OrderBy("$.key").ToArray().Select(x => JsonSerializer.Serialize(x)).Should().Equal(expected);
                    rows.Query().Where("$.key = 1").GetPlan()["index"]["name"].AsString.Should().Be("key", "the queries above read the index");
                    db.GetCollection("$indexes").Find("$.collection = 'rows'").Select(x => x["name"].AsString)
                        .Should().BeEquivalentTo("_id", "key");
                    db.Checkpoint();
                }
                using (var db = new LiteDatabase(new LiteEngine(this.Settings())))
                {
                    var rows = db.GetCollection("rows");
                    rows.Insert(Row(10, 20000));
                    rows.EnsureIndex("same", "$.same").Should().BeTrue();
                    rows.Count("$.same = 7").Should().Be(expected.Length + 1);
                }
            }

            public void Dispose() => _file.Dispose();
        }

        private static BsonDocument Row(int id, int length = 100) => new BsonDocument
        {
            ["_id"] = id, ["key"] = id, ["same"] = 7, ["payload"] = new string((char)('a' + id % 26), length)
        };

        /// <summary>A row whose unique key belongs to another one.</summary>
        private static BsonDocument Unique(int id, int key)
        {
            var row = Row(id);
            row["key"] = key;
            return row;
        }

        /// <summary>The first document takes new pages, which the rollback has to give back; then the statement fails.</summary>
        private static IEnumerable<BsonDocument> Documents(Action arm, BsonDocument first, BsonDocument last, Exception end = null)
        {
            yield return first;
            arm();
            if (end != null) throw end;
            yield return last;
        }

        private static void InsertWithPeer(Database file, EngineSettings settings = null)
        {
            using var peer = new SharedEngine(settings ?? file.Settings());
            peer.Insert("rows", new[] { Row(20) }, BsonAutoId.Int32);
        }

        private static void Attached(Exception failure, Exception rollback, string key = RollbackKey)
        {
#if !NET8_0_OR_GREATER
            // .NET Framework takes only serializable values, which the exceptions of LiteDB are not.
            if (!rollback.GetType().IsSerializable)
            {
                failure.Data[key].Should().BeOfType<string>().Which.Should().Contain(rollback.Message);
                return;
            }
#endif
            failure.Data[key].Should().BeSameAs(rollback);
        }

        private static LiteEngine Core(ILiteEngine engine) => engine as LiteEngine ?? (LiteEngine)Field(engine, "_engine");

        private static object Field(object target, string name) =>
            target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).GetValue(target);

        private static void OnAnotherThread(Action action)
        {
            var task = Task.Factory.StartNew(action, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            task.Wait(Bound).Should().BeTrue("nothing may still hold what this call needs");
        }
    }
}
