using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Issues
{
    /// <summary>
    /// What an upgrade refuses, what a healthy v4 file may contain, and how much work a hostile file can cause.
    /// </summary>
    public class Issue2826_Limits_Tests
    {
        private static BsonDocument[] Documents(int count) => Issue2826_Confirmation_Tests.Documents("rows", count);

        [Fact]
        public void Document_with_a_too_long_id_does_not_end_the_upgrade()
        {
            var builder = new V7Builder();
            builder.Add("rows", Documents(3).Concat(new[] { new BsonDocument { ["_id"] = new string('x', 2000) } }).ToArray());

            var result = Issue2826_Fixture.UpgradeAny(builder.Build().ToArray());

            result.Ids("rows").Should().Equal(1, 2, 3);
            result.Messages().Should().HaveCount(2).And.Contain(x => x.Contains("its _id has 2002 bytes")).And.OnlyContain(x => x.Length < 400);
        }

        [Fact]
        public void Numeric_ids_outside_of_int64_are_copied()
        {
            var ids = new BsonValue[] { double.NegativeInfinity, -1e300, 1, 1e300, double.MaxValue, double.PositiveInfinity };
            var builder = new V7Builder();
            builder.Add("rows", ids.Select(x => new BsonDocument { ["_id"] = x }).ToArray());

            var result = Issue2826_Fixture.UpgradeAny(builder.Build().ToArray());

            result["rows"].Select(x => x["_id"]).Should().Equal(ids);
            result.Messages().Should().BeEmpty();
        }

        /// <summary>v3 keeps parts of a millisecond in the index key only, and rounds the document</summary>
        [Fact]
        public void Dates_of_v3_with_parts_of_a_millisecond_are_copied()
        {
            var start = new DateTime(2017, 5, 5, 10, 0, 0, DateTimeKind.Utc);
            var entries = Enumerable.Range(0, 200).Select(i => start.AddTicks(6000 + i * 11000L)).Select(date => new V7Builder.Entry
            {
                DateTicks = date.Ticks,
                Key = date,
                Document = BsonSerializer.Serialize(new BsonDocument { ["_id"] = start.AddMilliseconds(Math.Round((date - start).TotalMilliseconds)) })
            }).Concat(new[] { DateTime.MinValue, DateTime.MaxValue }.Select(date => new V7Builder.Entry
            {
                DateTicks = Math.Max(date.Ticks, 1), Key = date, Document = BsonSerializer.Serialize(new BsonDocument { ["_id"] = date })
            })).ToArray();
            var builder = new V7Builder();
            builder.Add("rows", entries);

            var result = Issue2826_Fixture.UpgradeAny(builder.Build().ToArray());

            result["rows"].Should().HaveCount(202);
            result.Messages().Should().BeEmpty();
        }

        /// <summary>An update in v3 and v4 finds the document by a key that is equal in another type or spelling</summary>
        [Fact]
        public void Ids_that_v4_changed_by_an_update_are_no_damage()
        {
            var ids = new[]
            {
                new BsonValue[] { 1, 1L }, new BsonValue[] { 2, 2.0 }, new BsonValue[] { "caf\u00e9", "cafe\u0301" }, new BsonValue[] { "ab", "a\u00adb" }
            };
            var builder = new V7Builder();
            builder.Add("rows", ids.Select(x => new V7Builder.Entry { Key = x[0], Document = BsonSerializer.Serialize(new BsonDocument { ["_id"] = x[1] }) }).ToArray());

            var result = Issue2826_Fixture.UpgradeAny(builder.Build().ToArray());

            result["rows"].Should().HaveCount(4);
            result.Messages().Should().BeEmpty();
        }

        [Fact]
        public void Insert_accepts_numeric_ids_outside_of_int64()
        {
            using (var db = new LiteDatabase(new MemoryStream()))
            {
                var rows = db.GetCollection("rows");
                foreach (var id in new BsonValue[] { 5, 1e300, decimal.MaxValue, decimal.MinValue, 9223372036854775808d, double.NegativeInfinity }) rows.Insert(new BsonDocument { ["_id"] = id });

                using (var insert = db.Execute("INSERT INTO rows:INT VALUES {x: 1}")) insert.ToList();
                rows.Count("_id = 6").Should().Be(1);
            }
        }

        [Fact]
        public void Auto_id_after_a_number_outside_of_int64_fails_with_a_clear_error()
        {
            using (var file = new MemoryStream())
            {
                using (var db = new LiteDatabase(file)) db.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 1e300 });
                using (var db = new LiteDatabase(file))
                {
                    Action insert = () => db.Execute("INSERT INTO rows:INT VALUES {x: 1}").Dispose();

                    insert.Should().Throw<LiteException>().Which.Message.Should().Contain("a number that Int64 cannot hold");
                }
            }
        }

        [Fact]
        public void Leftover_of_a_refused_duplicate_is_not_reported()
        {
            var builder = new V7Builder { Leftover = 2 };
            builder.Add("rows", Documents(100));

            var result = Issue2826_Fixture.UpgradeAny(builder.Build().ToArray());

            result["rows"].Should().HaveCount(100);
            result.Messages().Should().BeEmpty();
        }

        [Fact]
        public void Files_and_chunks_are_copied()
        {
            var builder = new V7Builder();
            builder.Add("_files", new BsonDocument { ["_id"] = "f\\1", ["filename"] = "a.txt", ["mimeType"] = "text/plain", ["length"] = 9000, ["chunks"] = 2 });
            builder.Add("_chunks",
                new BsonDocument { ["_id"] = "f\\00000", ["data"] = new byte[8000] },
                new BsonDocument { ["_id"] = "f\\00001", ["data"] = new byte[1000] },
                new BsonDocument { ["_id"] = "note" });

            var result = Issue2826_Fixture.UpgradeAny(builder.Build().ToArray());

            result["_files"].Should().HaveCount(1);
            result["_chunks"].Select(x => x["_id"]["n"].AsInt32).Should().Equal(0, 1);
            result["_chunks"].Should().OnlyContain(x => x["_id"]["f"] == "f");
            result.Messages().Should().HaveCount(2).And.Contain(x => x.Contains("(_id \"note\")") && x.Contains("not the id of a file chunk"));
        }

        [Fact]
        public void Pages_with_more_than_64_documents_are_read_once()
        {
            var builder = new V7Builder();
            var rows = builder.Add("rows", Enumerable.Range(1, 500).Select(i => new BsonDocument { ["_id"] = i }).ToArray());
            builder.Build();
            rows.Max(x => x.Index).Should().BeGreaterThan(64);
            builder.Relink(rows[70], rows[400]);
            rows[400].Page.Should().NotBe(rows[70].Page);

            var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

            result.Ids("rows").Should().Equal(Enumerable.Range(1, 500));
            result.Messages().Should().ContainSingle().Which.Should().Contain($"(_id 71) was read at {rows[70].Address} ");
        }

        /// <summary>v4 has no limit for the size of a document</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Too_large_document_is_refused_when_healthy_and_reported_when_damaged(bool damaged)
        {
            var document = new byte[16_700_000];
            var prefix = BsonSerializer.Serialize(new BsonDocument { ["_id"] = 2, ["data"] = new byte[0] });
            prefix.CopyTo(document, 0);
            BitConverter.GetBytes(document.Length).CopyTo(document, 0);
            BitConverter.GetBytes(document.Length - prefix.Length).CopyTo(document, prefix.Length - 6);
            var builder = new V7Builder();
            var rows = builder.Add("rows", new V7Builder.Entry { Key = 1, Document = BsonSerializer.Serialize(new BsonDocument { ["_id"] = 1 }) }, new V7Builder.Entry { Key = 2, Document = document });
            builder.Build();
            if (damaged) builder.Set(rows[1].Extend + 2000, V7Image.NextPage, V7Image.None);
            var bytes = builder.ToArray();

            if (damaged)
            {
                var result = Issue2826_Fixture.UpgradeAny(bytes);
                result.Ids("rows").Should().Equal(1);
                result.Messages().Should().Contain(x => x.Contains("(_id 2)"));
                return;
            }

            AssertRefused(bytes, null, "has 16700000 bytes");
        }

        [Fact]
        public void Unfinished_write_of_v3_is_refused()
        {
            var builder = new V7Builder();
            builder.Add("rows", Documents(3));
            var bytes = builder.Build().ToArray();

            AssertRefused(bytes, path =>
            {
                var journal = Path.Combine(Path.GetDirectoryName(path), "old-journal.db");
                File.WriteAllBytes(journal, builder[2]);
                return journal;
            }, "Open the database once with LiteDB v3");
        }

        [Theory]
        [InlineData("empty")]
        [InlineData("v5 database")]
        [InlineData("v4 database")]
        public void Other_file_with_the_name_of_a_journal_is_ignored(string content)
        {
            var builder = new V7Builder();
            builder.Add("rows", Documents(3));
            var directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "litedb-2826-" + Guid.NewGuid().ToString("n")));
            try
            {
                var path = Path.Combine(directory.FullName, "old.db");
                var other = Path.Combine(directory.FullName, "old-journal.db");
                File.WriteAllBytes(path, builder.Build().ToArray());
                if (content == "v5 database") using (var db = new LiteDatabase(other)) db.GetCollection("rows").Insert(new BsonDocument());
                else File.WriteAllBytes(other, content == "empty" ? new byte[0] : builder.ToArray());

                using (var db = new LiteDatabase(new ConnectionString { Filename = path, Upgrade = true })) db.GetCollection("rows").Count().Should().Be(3);
            }
            finally
            {
                directory.Delete(true);
            }
        }

        /// <summary>The upgrade fails, changes no file, and works after the reason is gone</summary>
        private static void AssertRefused(byte[] bytes, Func<string, string> addFile, string message)
        {
            var directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "litedb-2826-" + Guid.NewGuid().ToString("n")));
            try
            {
                var path = Path.Combine(directory.FullName, "old.db");
                File.WriteAllBytes(path, bytes);
                var extra = addFile?.Invoke(path);
                var files = directory.GetFiles().Select(x => x.Name).ToList();
                Action open = () => new LiteDatabase(new ConnectionString { Filename = path, Upgrade = true }).Dispose();

                open.Should().Throw<LiteException>().Which.Message.Should().Contain(message);

                directory.GetFiles().Select(x => x.Name).Should().BeEquivalentTo(files);
                File.ReadAllBytes(path).SequenceEqual(bytes).Should().BeTrue();

                if (extra == null) return;

                File.Delete(extra);
                open.Should().NotThrow();
            }
            finally
            {
                directory.Delete(true);
            }
        }

        [Theory]
        [InlineData("wrong", LiteException.INVALID_PASSWORD)]
        [InlineData(null, LiteException.INVALID_PASSWORD)]
        public void Wrong_password_closes_the_file(string password, int code)
        {
            var image = new V7Image(true);
            using (var file = new TempFile())
            {
                File.WriteAllBytes(file.Filename, image.ToArray());
                Action open = () => new LiteDatabase(new ConnectionString { Filename = file.Filename, Password = password, Upgrade = true }).Dispose();

                open.Should().Throw<LiteException>().Which.ErrorCode.Should().Be(code);

                using (File.Open(file.Filename, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Read_error_is_not_taken_for_damage(bool denied)
        {
            var image = new V7Image(false);
            var page = image.Documents("integers")[9].Extend;
            using (var stream = new FailingStream(image.ToArray(), page * (long)V7Image.PageSize, denied ? new UnauthorizedAccessException() : (Exception)new IOException()))
            using (var reader = new FileReaderV7(new EngineSettings { DataStream = stream }, new List<FileReaderError>()))
            {
                reader.Open();
                Action read = () => { foreach (var name in reader.GetCollections()) reader.GetDocuments(name).Count(); };

                read.Should().Throw<IOException>();
            }
        }

        private sealed class FailingStream : MemoryStream
        {
            private readonly long _position;
            private readonly Exception _error;
            public FailingStream(byte[] bytes, long position, Exception error) : base(bytes) { _position = position; _error = error; }
            public override int Read(byte[] buffer, int offset, int count) => this.Position == _position ? throw _error : base.Read(buffer, offset, count);
        }

        /// <summary>v4 clears the flag before it cuts off the original pages: from then on the new pages count</summary>
        [Fact]
        public void Journal_of_a_finished_write_is_ignored()
        {
            var image = new V7Image(false);
            var page = image.Documents("integers")[20].Page;
            var journal = new byte[V7Image.PageSize];
            BitConverter.GetBytes(page).CopyTo(journal, 0);
            journal[4] = 4;
            var header = image[0].ToArray();
            // each write raises this number
            image.Set(0, 53, (ushort)(image.UInt16(0, 53) + 1));

            var result = Issue2826_Fixture.Upgrade(image, bytes: image.ToArray(journal, header));

            result.Lost.Should().BeEmpty();
            result.Errors.Should().BeEmpty();
        }

        [Theory]
        [InlineData("a.b", '(')]
        [InlineData("a.b", '+')]
        public void Too_complex_index_expression_is_refused_without_parsing_it(string start, char symbol)
        {
            var builder = new V7Builder { SecondIndex = "x=" + start + new string(symbol, 3000) };
            builder.Add("rows", Documents(1));

            Issue2826_Fixture.UpgradeAny(builder.Build().ToArray()).Messages().Should().Equal("Index `x` of collection `rows` was not created: its expression is too complex");
        }

        [Fact]
        public void Many_entries_that_lead_to_one_large_document_read_it_a_few_times()
        {
            var builder = new V7Builder();
            var rows = builder.Add("rows", Documents(2000).Concat(new[] { new BsonDocument { ["_id"] = 5000, ["data"] = new byte[4_000_000] } }).ToArray());
            builder.Build();
            foreach (var row in rows.Take(2000)) builder.Relink(row, rows[2000]);
            var stream = new CountingStream(builder.ToArray());
            var errors = new List<FileReaderError>();

            using (var reader = new FileReaderV7(new EngineSettings { DataStream = stream }, errors))
            {
                reader.Open();
                foreach (var name in reader.GetCollections()) reader.GetDocuments(name).Select(x => x["_id"].AsInt32).Should().Contain(5000).And.OnlyHaveUniqueItems();
            }

            // once for each entry would be 8 GB
            stream.Count.Should().BeLessThan(10 * stream.Length);
            for (var i = 1; i <= 2000; i++) errors.Should().Contain(x => x.Message.Contains($"(_id {i})"));
        }

        /// <summary>Each of many small blocks leads to the same large document</summary>
        [Theory]
        [InlineData("blocks without an entry")]
        [InlineData("entries of another collection")]
        [InlineData("chunks")]
        [InlineData("entries with one key")]
        [InlineData("pages of two collections")]
        [InlineData("one key that is no chunk")]
        [InlineData("one key that is no chunk, on contested pages")]
        public void Many_blocks_with_one_large_document_read_it_a_few_times(string shape)
        {
            var builder = new V7Builder();
            var large = builder.Add(shape == "chunks" ? "_chunks" : "large", new BsonDocument { ["_id"] = 5, ["data"] = new byte[4_000_000] });
            var second = builder.Add("second", new BsonDocument { ["_id"] = 5, ["data"] = new byte[20] });
            var rows = builder.Add(shape.StartsWith("one key that is no chunk") ? "_chunks" : "rows", Documents(1000));
            var other = builder.Add("other", Documents(1000));
            builder.Build();

            if (shape == "pages of two collections") builder.Relink(second[0], large[0]);

            if (shape == "entries of another collection")
            {
                foreach (var row in rows)
                {
                    builder.Relink(row, large[0]);
                    builder.Set(row.NodePage, row.LinkOffset - 4, 5u);
                }
            }
            else
            {
                foreach (var row in rows) builder.Set(row.Page, row.BlockOffset + 2, large[0].Extend);
                if (shape == "blocks without an entry") Array.Clear(builder[builder.CollectionPage(2)], 0, V7Image.PageSize);
                if (shape == "entries with one key" || shape == "pages of two collections" || shape.StartsWith("one key that is no chunk")) foreach (var row in rows) builder.Set(row.NodePage, row.LinkOffset - 4, 5u);
                if (shape == "pages of two collections") foreach (var row in rows) builder.Set(row.Page, row.BlockOffset + 8, 0x7fffffffu);
                if (shape == "entries with one key" || shape.EndsWith("contested pages")) for (var i = 0; i < rows.Count; i++) builder.Relink(other[i], rows[i]);
            }

            var stream = new CountingStream(builder.ToArray());

            using (var reader = new FileReaderV7(new EngineSettings { DataStream = stream }, new List<FileReaderError>()))
            {
                reader.Open();
                foreach (var name in reader.GetCollections()) reader.GetDocuments(name).Count(x => x["data"].AsBinary.Length > 20).Should().BeLessThan(2);
            }

            stream.Count.Should().BeLessThan(20 * stream.Length);
        }

        [Fact]
        public void Many_entries_of_one_large_document_that_is_no_chunk_read_it_a_few_times()
        {
            var builder = new V7Builder();
            var rows = builder.Add("_chunks", Enumerable.Range(0, 400).Select(i => new V7Builder.Entry
            {
                Key = $"f\\{i:00000}",
                Document = BsonSerializer.Serialize(new BsonDocument { ["_id"] = i == 0 ? "abc" : $"f\\{i:00000}", ["data"] = new byte[i == 0 ? 4_000_000 : 20] })
            }).ToArray());
            builder.Build();
            foreach (var row in rows.Skip(1)) builder.Relink(row, rows[0]);

            var stream = new CountingStream(builder.ToArray());

            using (var reader = new FileReaderV7(new EngineSettings { DataStream = stream }, new List<FileReaderError>()))
            {
                reader.Open();
                reader.GetDocuments("_chunks").Count().Should().BeLessThan(400);
            }

            stream.Count.Should().BeLessThan(20 * stream.Length);
        }

        private sealed class CountingStream : MemoryStream
        {
            public long Count;
            public CountingStream(byte[] bytes) : base(bytes) { }
            public override int Read(byte[] buffer, int offset, int count) { this.Count += count; return base.Read(buffer, offset, count); }
        }
    }
}
