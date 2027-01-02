using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Tests.Engine;
using Xunit;

namespace LiteDB.Tests.Regressions
{
    /// <summary>
    /// LiteDB 5.0.0 to 5.0.5 stored LIMIT_SIZE in header bytes 92 to 95 and later 5.x releases left it there. The engine
    /// took those bytes for its collation stamp and refused the file. EarlyV5Files.zip was written by the released
    /// packages, see tools/EarlyV5Fixture: 40 rows, 60 in continued.db, with a unique, a plain and a computed index.
    /// </summary>
    [Trait("Category", "RegressionSince5021")]
    public class EarlyV5Files_Tests
    {
        public static TheoryData<string, bool> Files
        {
            get
            {
                var data = new TheoryData<string, bool>();
                foreach (var entry in new[] { "v500.db", "limit.db", "encrypted.db", "wal.db", "continued.db" })
                {
                    data.Add(entry, false);
                    data.Add(entry, true);
                }
                return data;
            }
        }

        [Theory]
        [MemberData(nameof(Files))]
        public void Writable_open_migrates_the_file_with_every_document(string entry, bool shared)
        {
            using var file = Extract(entry);
            var count = Count(entry);
            using (var db = Open(file, entry, shared))
            {
                Verify(db, count);
                // 5.0.6 and later ignore the old limit too.
                db.LimitSize.Should().Be(long.MaxValue);
                db.CheckpointSize.Should().Be(entry == "wal.db" ? 0 : 1000);
                db.Timeout.Should().Be(TimeSpan.FromMinutes(1));
                db.UtcDate.Should().BeFalse();
                db.UserVersion.Should().Be(entry == "continued.db" ? 21 : 0);
                db.GetCollection("rows").Insert(Row(count + 1, 1000));
                db.Checkpoint();
            }

            // The finished migration replaced the limit with a stamp, which the next open validates.
            var header = Header(file.Filename, Password(entry));
            header[HeaderPage.P_FILE_VERSION].Should().BeGreaterOrEqualTo(HeaderPage.INDEX_FILE_VERSION);
            header[EnginePragmas.P_INDEX_ORDER_VERSION].Should().Be(EnginePragmas.INDEX_ORDER_VERSION);
            BitConverter.ToUInt32(header, EnginePragmas.P_COLLATION_STAMP)
                .Should().Be(CollationFingerprint.Compute(new HeaderPage(new PageBuffer(header, 0, 0)).Pragmas.Collation));

            using (var db = Open(file, entry, shared))
            {
                Verify(db, count + 1);
                db.Rebuild();
                Verify(db, count + 1);
                db.CollectionExists("_rebuild_errors").Should().BeFalse();
            }
        }

        [Theory]
        [MemberData(nameof(Files))]
        public void Read_only_open_asks_for_the_migration_or_scans_and_changes_nothing(string entry, bool shared)
        {
            using var file = Extract(entry);
            var data = File.ReadAllBytes(file.Filename);
            var logName = FileHelper.GetLogFile(file.Filename);
            var log = File.Exists(logName) ? File.ReadAllBytes(logName) : null;

            Action refused = () =>
            {
                using var db = Open(file, entry, shared, x => { x.ReadOnly = true; x.LegacyIndexScan = false; });
                db.GetCollection("rows").Count();
            };
            refused.Should().Throw<LiteException>().WithMessage("*requires migration*");
            using (var db = Open(file, entry, shared, x => x.ReadOnly = true)) Verify(db, Count(entry));

            File.ReadAllBytes(file.Filename).Should().Equal(data);
            if (log == null) return;
            File.ReadAllBytes(logName).Should().Equal(log);
            File.Delete(logName);
        }

        [Theory]
        [InlineData("v500.db")]
        [InlineData("limit.db")]
        [InlineData("wal.db")]
        [InlineData("continued.db")]
        public void Auto_rebuild_of_a_marked_file_keeps_every_document(string entry)
        {
            using var file = Extract(entry);
            var bytes = File.ReadAllBytes(file.Filename);
            bytes[HeaderPage.P_INVALID_DATAFILE_STATE] = 1;
            File.WriteAllBytes(file.Filename, bytes);

            using var db = Open(file, entry, false, x => x.AutoRebuild = true);
            Verify(db, Count(entry));
            db.LimitSize.Should().Be(long.MaxValue);
            db.CollectionExists("_rebuild_errors").Should().BeFalse();
        }

        [Theory]
        [InlineData(32768)]
        [InlineData(int.MaxValue)]
        [InlineData(int.MinValue)] // 2 GB, the low half of a larger limit
        [InlineData(1)]
        public void Any_old_limit_is_accepted(int limit)
        {
            using var file = Extract("limit.db");
            IndexMigrationFixtures.Rewrite(file.Filename, null,
                header => BitConverter.GetBytes(limit).CopyTo(header, EnginePragmas.P_COLLATION_STAMP));
            using var db = Open(file, "limit.db", false);
            Verify(db, 40);
        }

        // The versions are raised before the transaction that rebuilds the indexes, so the old limit is still there if
        // that transaction never commits.
        [Theory]
        [InlineData(HeaderPage.CHECKSUM_FILE_VERSION, false)]
        [InlineData(HeaderPage.INDEX_FILE_VERSION, false)]
        [InlineData(HeaderPage.CHECKSUM_FILE_VERSION, true)]
        [InlineData(HeaderPage.INDEX_FILE_VERSION, true)]
        public void Interrupted_migration_is_repeated(byte version, bool shared)
        {
            using var file = new TempFile();
            using (var db = new LiteDatabase(file.Filename))
            {
                var rows = db.GetCollection("rows");
                rows.EnsureIndex("n", true);
                rows.EnsureIndex("upper", "UPPER($.name)");
                rows.Insert(Enumerable.Range(1, 40).Select(id => Row(id, 41 - id)));
            }
            IndexMigrationFixtures.Rewrite(file.Filename, null, header =>
            {
                header[HeaderPage.P_FILE_VERSION] = version;
                header[EnginePragmas.P_INDEX_ORDER_VERSION] = 0;
                BitConverter.GetBytes(-1).CopyTo(header, EnginePragmas.P_COLLATION_STAMP);
            });

            using (var db = Open(file, "v500.db", shared)) Verify(db, 40);
            Header(file.Filename, null)[EnginePragmas.P_INDEX_ORDER_VERSION].Should().Be(EnginePragmas.INDEX_ORDER_VERSION);
            using (var db = Open(file, "v500.db", shared)) Verify(db, 40);
        }

        // 5.0.0 to 5.0.3 on .NET 8 linked every index entry behind the end of its index. 5.0.21 finds these documents by
        // _id, but not in a scan. The migration scans: it would finish with empty collections.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Entries_behind_the_end_of_an_index_are_refused_and_rebuilt(bool shared)
        {
            using var file = Extract("behind-end.db");
            var original = File.ReadAllBytes(file.Filename);
            Action scan = () =>
            {
                using var db = Open(file, "behind-end.db", shared, x => { x.ReadOnly = true; x.LegacyIndexScan = true; });
                db.GetCollection("rows").FindAll().ToArray();
            };
            scan.Should().Throw<LiteException>().WithMessage("*entries behind its end*auto-rebuild*");
            File.ReadAllBytes(file.Filename).Should().Equal(original);

            Action open = () =>
            {
                using var db = Open(file, "behind-end.db", shared);
                db.GetCollection("rows").Count();
            };
            open.Should().Throw<LiteException>().WithMessage("*entries behind its end*auto-rebuild*")
                .Which.ErrorCode.Should().Be(LiteException.INVALID_DATAFILE_STATE);
            var marked = File.ReadAllBytes(file.Filename);
            marked[HeaderPage.P_INVALID_DATAFILE_STATE] = original[HeaderPage.P_INVALID_DATAFILE_STATE];
            marked.Should().Equal(original, "only the mark for AutoRebuild may change");

            using (var db = Open(file, "behind-end.db", shared, x => x.AutoRebuild = true))
            {
                Verify(db, 40);
                db.CollectionExists("_rebuild_errors").Should().BeFalse();
            }
            using (var db = Open(file, "behind-end.db", shared)) Verify(db, 40);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Read_only_scan_refuses_only_the_collection_with_entries_behind_the_end(bool shared)
        {
            using var file = new TempFile();
            using (var engine = new LiteEngine(new EngineSettings { Filename = file.Filename }))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                db.GetCollection("customers").Insert(new BsonDocument { ["_id"] = 1 });
                db.GetCollection("orders").Insert(new BsonDocument { ["_id"] = 1, ["customer"] = new BsonDocument { ["$id"] = 1, ["$ref"] = "customers" } });
                var monitor = (TransactionMonitor)typeof(LiteEngine).GetField("_monitor", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(engine);
                var transaction = monitor.GetTransaction(true, false, out _);
                var snapshot = transaction.CreateSnapshot(LockMode.Write, "customers", false);
                var service = new IndexService(snapshot, Collation.Binary, uint.MaxValue);
                var index = snapshot.CollectionPage.PK;
                var node = service.FindAll(index, Query.Ascending).Single();
                service.GetNode(index.Head).SetNext(0, index.Tail);
                service.GetNode(index.Tail).SetNext(0, node.Position);
                transaction.Commit();
                monitor.ReleaseTransaction(transaction);
            }
            IndexMigrationFixtures.Rewrite(file.Filename, null, header =>
            {
                header[HeaderPage.P_FILE_VERSION] = HeaderPage.FILE_VERSION;
                header[EnginePragmas.P_INDEX_ORDER_VERSION] = 0;
            });

            using var scan = Open(file, "v500.db", shared, x => { x.ReadOnly = true; x.LegacyIndexScan = true; });
            Action direct = () => scan.GetCollection("customers").FindAll().ToArray();
            Action included = () => scan.GetCollection("orders").Include("$.customer").FindAll().ToArray();
            direct.Should().Throw<LiteException>().WithMessage("*entries behind its end*");
            included.Should().Throw<LiteException>().WithMessage("*entries behind its end*");
            scan.GetCollection("orders").FindAll().Should().HaveCount(1);
        }

        // Without a revision the bytes say nothing; with one they are a stamp and must match, whatever wrote them.
        [Fact]
        public void Old_limit_in_a_migrated_file_is_still_refused()
        {
            using var file = Extract("v500.db");
            using (var db = Open(file, "v500.db", false)) Verify(db, 40);
            IndexMigrationFixtures.Rewrite(file.Filename, null,
                header => BitConverter.GetBytes(-1).CopyTo(header, EnginePragmas.P_COLLATION_STAMP));
            var bytes = File.ReadAllBytes(file.Filename);

            Action open = () => Open(file, "v500.db", false).Dispose();
            open.Should().Throw<LiteException>().WithMessage("*ordering/collation differs*");
            File.ReadAllBytes(file.Filename).Should().Equal(bytes);
        }

        private static void Verify(LiteDatabase db, int count)
        {
            db.GetCollectionNames().Should().Equal("rows");
            var rows = db.GetCollection("rows");
            rows.FindAll().OrderBy(x => x["_id"].AsInt32).Select(x => x["name"].AsString)
                .Should().Equal(Enumerable.Range(1, count).Select(x => "row" + x));
            rows.Query().OrderBy("$.n").ToArray().Select(x => x["n"].AsInt32).Should().BeInAscendingOrder().And.HaveCount(count);
            for (var id = 1; id <= count; id++)
            {
                var row = rows.FindById(id);
                rows.Find(Query.EQ("n", row["n"])).Single()["_id"].AsInt32.Should().Be(id);
                rows.Find(Query.EQ("name", "row" + id)).Single()["_id"].AsInt32.Should().Be(id);
                rows.Find(Query.EQ("UPPER($.name)", "ROW" + id)).Single()["_id"].AsInt32.Should().Be(id);
            }
        }

        private static BsonDocument Row(int id, int n) => new BsonDocument { ["_id"] = id, ["name"] = "row" + id, ["n"] = n };

        private static int Count(string entry) => entry == "continued.db" ? 60 : 40;

        private static string Password(string entry) => entry == "encrypted.db" ? "secret" : null;

        private static LiteDatabase Open(TempFile file, string entry, bool shared, Action<ConnectionString> change = null)
        {
            var settings = new ConnectionString
            {
                Filename = file.Filename, Password = Password(entry), Connection = shared ? ConnectionType.Shared : ConnectionType.Direct
            };
            change?.Invoke(settings);
            return new LiteDatabase(settings);
        }

        private static byte[] Header(string filename, string password)
        {
            var bytes = new byte[Constants.PAGE_SIZE];
            using var data = new MemoryStream(File.ReadAllBytes(filename));
            using var factory = new StreamFactory(data, password);
            using var stream = factory.GetStream(false, false);
            stream.ReadRequired(bytes, 0, bytes.Length);
            return bytes;
        }

        private static TempFile Extract(string entry)
        {
            var file = new TempFile();
            using var zip = ZipFile.OpenRead(ArtifactFixtures.Path("EarlyV5Files.zip"));
            zip.GetEntry(entry).ExtractToFile(file.Filename, true);
            if (entry == "wal.db") zip.GetEntry("wal-log.db").ExtractToFile(FileHelper.GetLogFile(file.Filename), true);
            return file;
        }
    }
}
