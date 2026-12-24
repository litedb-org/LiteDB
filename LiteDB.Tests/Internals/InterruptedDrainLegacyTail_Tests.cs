using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Tests;
using Xunit;
using static LiteDB.Constants;

namespace LiteDB.Internals
{
    /// <summary>
    /// The first writable open of a 5.x database copies the 5.x log into the data file and appends a header
    /// journal to that log before the copy. An open that stops there leaves a database 5.0.21 still opens:
    /// it ignores the unconfirmed journal and appends its commits behind it. The journal's second page then
    /// was "not a valid page of its type" for v6, which refused a log 5.0.21 reads completely.
    ///
    /// The databases are the process-crash images the LiteDB 5.0.21 package wrote. Each write of the open is
    /// failed in turn, together with every later one, as when the process is killed there.
    /// scripts/test-index-compatibility.py repeats this with the 5.0.21 package and killed processes.
    /// </summary>
    [Trait("Category", "RegressionSince5021")]
    public class InterruptedDrainLegacyTail_Tests
    {
        [Theory]
        [InlineData(null)]
        [InlineData("wal-secret")]
        public void Commits_of_5_0_21_behind_the_journal_of_an_interrupted_drain_are_replayed(string password)
        {
            var original = new Image(password);
            var journals = 0;
            var stops = 0;
            for (; ; stops++)
            {
                var image = original.Copy();
                if (!image.StopAtWrite(stops)) break;
                if (image.Version != 8) { image.Expect(0, readOnly: false); continue; } // 5.x cannot append any more

                image.AppendLegacyCommit(userVersion: 123);
                if (image.HasDrainDescriptor()) journals++;
                image.Expect(123, readOnly: true);
                image.Expect(123, readOnly: false);
                image.Version.Should().BeGreaterOrEqualTo(HeaderPage.CHECKSUM_FILE_VERSION, "the open converts the file");
                image.Expect(123, readOnly: false);
            }
            journals.Should().BeGreaterThan(1, $"some of the {stops} stops must lie between the journal and the end of the copy");
        }

        /// <summary>
        /// A crash can also tear the journal, so its checksum cannot decide. It holds no redo either way.
        /// </summary>
        [Fact]
        public void Commits_of_5_0_21_behind_a_torn_journal_are_replayed()
        {
            var original = new Image(null);
            var torn = 0;
            for (var stop = 0; ; stop++)
            {
                var image = original.Copy();
                if (!image.StopAtWrite(stop) || image.Version != 8) break;
                if (!image.HasDrainDescriptor()) continue;
                image.ClearEnd(PAGE_SIZE / 2);
                image.AppendLegacyCommit(userVersion: 123);
                image.Expect(123, readOnly: true);
                image.Expect(123, readOnly: false);
                torn++;
            }
            torn.Should().BeGreaterThan(0);
        }

        /// <summary>Only the journal's own page is passed over: at another place, or confirmed, it is a foreign page.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_journal_page_that_the_drain_did_not_write_there_is_refused(bool confirmed)
        {
            var image = new Image(null);
            var page = new BufferSlice(new byte[PAGE_SIZE], 0, PAGE_SIZE);
            page.Write(0x314C4E524A42444C, 132); // LDBJRNL1, then the position of the journal's first page
            page.Write(image.LogLength - (confirmed ? PAGE_SIZE : 0), 140);
            page.Write(1000u, BasePage.P_TRANSACTION_ID);
            page.Write(confirmed, BasePage.P_IS_CONFIRMED);
            image.Append(page);

            var before = image.Copy();
            Action open = () => image.Expect(0, readOnly: false);
            open.Should().Throw<LiteException>().Where(x => x.ErrorCode == LiteException.INVALID_DATABASE)
                .WithMessage("*page (ID 0) that is not a valid page*Nothing was changed. Keep both files*");
            image.SameAs(before).Should().BeTrue("a refused open changes neither file");
        }

        private sealed class Image
        {
            private readonly string _password;
            private readonly int _documents;
            private readonly int _sevens;
            private byte[] _data;
            private byte[] _log;

            internal Image(string password)
            {
                _password = password;
                (_documents, _sevens) = password == null ? (101, 21) : (65, 15);
                using var zip = new ZipArchive(File.OpenRead(ArtifactFixtures.Path(
                    password == null ? "WalCrash_5_0_21.zip" : "EncryptedWalCrash_5_0_21.zip")), ZipArchiveMode.Read);
                _data = Read(zip.Entries.Single(x => x.Name.EndsWith(".db") && !x.Name.EndsWith("-log.db")));
                _log = Read(zip.Entries.Single(x => x.Name.EndsWith("-log.db")));
            }

            private Image(Image other)
            {
                (_password, _documents, _sevens, _data, _log) = (other._password, other._documents, other._sevens, other._data, other._log);
            }

            internal Image Copy() => new Image(this);

            internal bool SameAs(Image other) => _data.SequenceEqual(other._data) && _log.SequenceEqual(other._log);

            internal long LogLength => _log.Length;

            internal byte Version => this.Page(_data, 0)[HeaderPage.P_FILE_VERSION];

            /// <summary>Open the files until write number <paramref name="stop"/>. False when the open needs fewer.</summary>
            internal bool StopAtWrite(int stop)
            {
                var writes = new Writes { Left = stop };
                using var data = new StoppingStream(_data, writes);
                using var log = new StoppingStream(_log, writes);
                try { using (this.Open(data, log, readOnly: false)) { } }
                catch (IOException ex) when (ex.Message == "the process is gone") { }
                (_data, _log) = (data.ToArray(), log.ToArray());
                return writes.Left < 0;
            }

            /// <summary>What 5.0.21 appends for a changed pragma: its header page, confirmed, with the next transaction ID.</summary>
            internal void AppendLegacyCommit(int userVersion)
            {
                var header = this.Page(_data, 0);
                var transactionID = 0u;
                this.EachLogPage((page, _) =>
                {
                    // As its RestoreIndex: the last page counts, and a confirmed header replaces the header.
                    transactionID = page.ReadUInt32(BasePage.P_TRANSACTION_ID);
                    if (page.ReadBool(BasePage.P_IS_CONFIRMED) && page.ReadByte(BasePage.P_PAGE_TYPE) == (byte)PageType.Header)
                        header = page.Array;
                });
                var commit = new BufferSlice(header, 0, PAGE_SIZE);
                commit.Write(transactionID + 1, BasePage.P_TRANSACTION_ID);
                commit.Write(true, BasePage.P_IS_CONFIRMED);
                commit.Write(userVersion, EnginePragmas.P_USER_VERSION);
                this.Append(commit);
            }

            internal void Append(BufferSlice page)
            {
                using var log = ChecksumTestFiles.Copy(_log);
                using (var factory = new StreamFactory(log, _password))
                using (var stream = factory.GetStream(true, false))
                {
                    stream.Position = stream.Length - stream.Length % PAGE_SIZE; // 5.0.21 writes over a page that is not complete
                    stream.Write(page.Array, 0, PAGE_SIZE);
                }
                _log = log.ToArray();
            }

            internal void ClearEnd(int count)
            {
                _log = (byte[])_log.Clone();
                Array.Clear(_log, _log.Length - count, count);
            }

            internal bool HasDrainDescriptor()
            {
                var found = false;
                this.EachLogPage((page, position) => found |= HeaderJournal.IsDrainDescriptor(page, position));
                return found;
            }

            /// <summary>Every commit is there; a read-only open changes nothing.</summary>
            internal void Expect(int userVersion, bool readOnly)
            {
                using var data = ChecksumTestFiles.Copy(_data);
                using var log = ChecksumTestFiles.Copy(_log);
                using (var engine = this.Open(data, log, readOnly))
                using (var db = new LiteDatabase(engine, disposeOnClose: false))
                {
                    var values = db.GetCollection(db.GetCollectionNames().Single()).FindAll().Select(x => x["value"].AsInt32).ToArray();
                    values.Should().HaveCount(_documents);
                    values.Count(x => x == 7).Should().Be(_sevens);
                    db.UserVersion.Should().Be(userVersion, "the last commit of 5.0.21 was acknowledged");
                }
                if (readOnly) (data.ToArray().SequenceEqual(_data) && log.ToArray().SequenceEqual(_log)).Should().BeTrue();
                (_data, _log) = (data.ToArray(), log.ToArray());
            }

            private LiteEngine Open(Stream data, Stream log, bool readOnly) => new LiteEngine(new EngineSettings
            { DataStream = data, LogStream = log, Password = _password, ReadOnly = readOnly, LegacyIndexScan = readOnly });

            private void EachLogPage(Action<BufferSlice, long> action)
            {
                if (_log.Length == 0) return;
                using var log = ChecksumTestFiles.Copy(_log);
                using var factory = new StreamFactory(log, _password);
                using var stream = factory.GetStream(false, false);
                for (long position = 0; position + PAGE_SIZE <= stream.Length; position += PAGE_SIZE)
                {
                    var page = new byte[PAGE_SIZE];
                    stream.Position = position;
                    stream.ReadRequired(page, 0, PAGE_SIZE);
                    action(new BufferSlice(page, 0, PAGE_SIZE), position);
                }
            }

            private byte[] Page(byte[] file, long position)
            {
                using var bytes = ChecksumTestFiles.Copy(file);
                using var factory = new StreamFactory(bytes, _password);
                using var stream = factory.GetStream(false, false);
                var page = new byte[PAGE_SIZE];
                stream.Position = position;
                stream.ReadRequired(page, 0, PAGE_SIZE);
                return page;
            }

            private static byte[] Read(ZipArchiveEntry entry)
            {
                using var stream = entry.Open();
                using var bytes = new MemoryStream();
                stream.CopyTo(bytes);
                return bytes.ToArray();
            }
        }

        private sealed class Writes
        {
            internal int Left;

            internal void Next()
            {
                if (Left-- <= 0) { Left = -1; throw new IOException("the process is gone"); }
            }
        }

        private sealed class StoppingStream : MemoryStream
        {
            private readonly Writes _writes;

            internal StoppingStream(byte[] content, Writes writes)
            {
                base.Write(content, 0, content.Length);
                Position = 0;
                _writes = writes;
            }

            public override void Write(byte[] buffer, int offset, int count)
            {
                _writes?.Next();
                base.Write(buffer, offset, count);
            }

            public override void SetLength(long value)
            {
                _writes?.Next();
                base.SetLength(value);
            }
        }
    }
}
