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
    /// Upgrade of v4 files with broken page links: it ends, keeps every document that can be read, and
    /// reports every other one.
    /// </summary>
    public class Issue2826_Tests
    {
        private const string Rows = "integers";
        private const int Large = 9 * 13; // this document has 20 KB in a chain of 6 extend pages

        public static IEnumerable<object[]> Variants(params string[] damages) =>
            damages.SelectMany(x => new[] { new object[] { x, false }, new object[] { x, true } });

        [Theory]
        [InlineData(false, ConnectionType.Direct)]
        [InlineData(true, ConnectionType.Direct)]
        [InlineData(false, ConnectionType.Shared)]
        [InlineData(true, ConnectionType.Shared)]
        public void Intact_file_is_upgraded_without_any_report(bool encrypted, ConnectionType connection)
        {
            var result = Issue2826_Fixture.Upgrade(new V7Image(encrypted), connection);

            result.Lost.Should().BeEmpty();
            result.Errors.Should().BeEmpty();
        }

        [Fact]
        public void Intact_file_keeps_its_indexes_and_user_version()
        {
            var image = new V7Image(false);
            image.Set(0, 25 + 27 + 1 + 2 + 4 + 4, (ushort)77);
            using (var stream = new MemoryStream(image.ToArray()))
            using (var reader = new FileReaderV7(new EngineSettings { DataStream = stream }, new List<FileReaderError>()))
            {
                reader.Open();
                reader.GetPragmas()[Pragmas.USER_VERSION].AsInt32.Should().Be(77);

                foreach (var name in reader.GetCollections())
                {
                    var page = image[image.CollectionPage(name)];

                    reader.GetIndexes(name).Select(x => $"{x.Expression} {x.Unique}").Should().Equal(image.Indexes(name).Skip(1)
                        .Select(x => $"{x.Name.Substring(x.Name.IndexOf('=') + 1)} {page[x.UniqueOffset] != 0}")).And.Contain(x => x.EndsWith("True")).And.Contain(x => x.EndsWith("False"));
                }
            }
        }

        public static IEnumerable<object[]> ExtendDamages() => Variants(
            "first page links to itself", "last page but one links to the first", "link past the end", "link far past 4 GB",
            "link to a data page", "link to an empty page id", "chain ends early", "link into another document",
            "block links to itself", "block links past the end", "block links into another document", "block links to another document",
            "block links to a document of another collection", "page is zeroed", "page is not full", "document length is negative");

        [Theory]
        [MemberData(nameof(ExtendDamages))]
        public void Broken_extend_link_loses_only_its_document(string damage, bool encrypted)
        {
            var image = new V7Image(encrypted);
            var blocks = image.Documents(Rows);
            var block = blocks[Large];
            var chain = image.ExtendChain(block);
            var other = image.ExtendChain(blocks[Large + 9]);
            chain.Should().HaveCountGreaterThan(3);

            void Link(int page, uint target) => image.Set(chain[page], V7Image.NextPage, target);
            void Start(uint target) => image.Set(block.Page, block.ExtendOffset, target);

            switch (damage)
            {
                case "first page links to itself": Link(0, chain[0]); break;
                case "last page but one links to the first": Link(chain.Count - 2, chain[0]); break;
                case "link past the end": Link(1, (uint)image.PageCount + 5); break;
                case "link far past 4 GB": Link(1, uint.MaxValue - 1); break;
                case "link to a data page": Link(1, block.Page); break;
                case "link to an empty page id": Link(1, 0); break;
                case "chain ends early": Link(1, V7Image.None); break;
                case "link into another document": Link(1, other[2]); break;
                case "block links to itself": Start(block.Page); break;
                case "block links past the end": Start((uint)image.PageCount); break;
                case "block links into another document": Start(other[1]); break;
                case "block links to another document": Start(other[0]); break;
                case "block links to a document of another collection": Start(image.ExtendChain(image.Documents("strings")[9])[0]); break;
                case "page is zeroed": Array.Clear(image[chain[2]], 0, V7Image.PageSize); break;
                case "page is not full": image.Set(chain[1], V7Image.ItemCount, (ushort)4000); break;
                case "document length is negative": image.Set(chain[0], 25, 0x80000000u); break;
                default: throw new ArgumentException(damage);
            }

            var result = Issue2826_Fixture.Upgrade(image);

            result.Lost.Should().Equal(Rows + "/" + Large);
            result.Errors.Should().Contain(x => x.Contains($"(_id {Large})"));
            result.Errors.Length.Should().BeLessThan(5);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Shared_upgrade_survives_a_cycle(bool encrypted)
        {
            var image = new V7Image(encrypted);
            var page = image.Documents(Rows)[Large].Extend;
            image.Set(page, V7Image.NextPage, page);

            Issue2826_Fixture.Upgrade(image, ConnectionType.Shared).Lost.Should().Equal(Rows + "/" + Large);
        }

        [Fact]
        public void Complete_document_is_kept_when_only_the_end_of_its_chain_is_damaged()
        {
            var image = new V7Image(false);
            var last = image.ExtendChain(image.Documents(Rows)[Large]).Last();
            image.Set(last, V7Image.NextPage, last);

            var result = Issue2826_Fixture.Upgrade(image);

            result.Lost.Should().BeEmpty();
            result.Errors.Should().ContainSingle().Which.Should().Contain($"extend page {last}");
        }

        [Fact]
        public void Wrong_back_link_alone_loses_nothing()
        {
            var image = new V7Image(false);
            var chain = image.ExtendChain(image.Documents(Rows)[Large]);
            image.Set(chain[0], V7Image.PrevPage, 3u);
            image.Set(chain[2], V7Image.PrevPage, chain[0]);

            var result = Issue2826_Fixture.Upgrade(image);

            result.Errors.Should().HaveCount(2).And.OnlyContain(x => x.Contains("wrong back link"));
            result.Lost.Should().BeEmpty();
        }

        [Fact]
        public void Cycle_needs_little_memory()
        {
            var image = new V7Image(false);
            foreach (var name in Corpus.Collections)
            {
                foreach (var page in image.Documents(name).Values.Where(x => x.Extend != V7Image.None).Select(x => x.Extend))
                {
                    image.Set(page, V7Image.NextPage, page);
                }
            }
            var bytes = image.ToArray();
#if !NETFRAMEWORK
            var before = GC.GetAllocatedBytesForCurrentThread();
#endif
            var result = Issue2826_Fixture.Read(image, bytes);
#if !NETFRAMEWORK
            // on dev the first of these documents alone allocates gigabytes
            (GC.GetAllocatedBytesForCurrentThread() - before).Should().BeLessThan(200_000_000);
#endif
            result.Lost.Should().HaveCount(4 * 29);
            result.Errors.Should().HaveCount(4 * 29 + 4, "each document and the count of each collection");
        }

        public static IEnumerable<object[]> IndexDamages() => Variants(
            "next past the end", "next to itself", "next into another collection", "next is empty", "next and previous of one entry",
            "head past the end", "head into another collection", "tail past the end", "head and tail past the end",
            "index page is zeroed", "page has more entries than it holds", "page has fewer entries than it holds");

        [Theory]
        [MemberData(nameof(IndexDamages))]
        public void Broken_id_index_loses_no_document(string damage, bool encrypted)
        {
            var image = new V7Image(encrypted);
            var collection = image.CollectionPage(Rows);
            var index = image.Indexes(Rows)[0];
            var foreign = image.Indexes("strings")[0];
            var chain = image.Chain(index);
            var node = chain[100];
            var page = chain.First(x => x.Page != index.HeadPage && x.Page != index.TailPage).Page;

            switch (damage)
            {
                case "next past the end": image.Set(node.Page, node.NextOffset(), 1_000_000u); break;
                case "next to itself":
                    image.Set(node.Page, node.NextOffset(), node.Page);
                    image.Set(node.Page, node.NextOffset() + 4, (ushort)node.Index);
                    break;
                case "next into another collection": image.Set(node.Page, node.NextOffset(), foreign.HeadPage); break;
                case "next is empty": image.Set(node.Page, node.NextOffset(), V7Image.None); break;
                case "next and previous of one entry":
                    image.Set(node.Page, node.NextOffset(), 1_000_000u);
                    image.Set(node.Page, node.PrevOffset(), 1_000_000u);
                    break;
                case "head past the end": image.Set(collection, index.HeadOffset, 1_000_000u); break;
                case "head into another collection": image.Set(collection, index.HeadOffset, foreign.HeadPage); break;
                case "tail past the end": image.Set(collection, index.TailOffset, 1_000_000u); break;
                case "head and tail past the end":
                    image.Set(collection, index.HeadOffset, 1_000_000u);
                    image.Set(collection, index.TailOffset, 1_000_000u);
                    break;
                case "index page is zeroed": Array.Clear(image[page], 0, V7Image.PageSize); break;
                case "page has more entries than it holds": image.Set(page, V7Image.ItemCount, ushort.MaxValue); break;
                case "page has fewer entries than it holds": image.Set(page, V7Image.ItemCount, (ushort)1); break;
                default: throw new ArgumentException(damage);
            }

            var result = Issue2826_Fixture.Upgrade(image);

            result.Lost.Should().BeEmpty();
            result.Errors.Should().NotBeEmpty();
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Entry_that_leads_to_a_wrong_document_does_not_move_that_document(bool encrypted)
        {
            var image = new V7Image(encrypted);
            var node = image.Chain(image.Indexes(Rows)[0])[7];
            var target = image.Documents("strings")[5];
            image.Set(node.Page, node.DataBlockOffset, target.Page);
            image.Set(node.Page, node.DataBlockOffset + 4, target.Index);

            // another index of the same collection still leads to the right document
            var result = Issue2826_Fixture.Upgrade(image);

            result.Lost.Should().BeEmpty();
            result.Errors.Should().ContainSingle().Which.Should().Contain("(_id 7)");
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Lost_data_page_loses_and_names_only_its_documents(bool encrypted)
        {
            var image = new V7Image(encrypted);
            var page = image.Documents(Rows)[Large + 1].Page;
            var lost = image.Documents(Rows).Where(x => x.Value.Page == page).Select(x => x.Key).OrderBy(x => x).ToList();
            Array.Clear(image[page], 0, V7Image.PageSize);

            var result = Issue2826_Fixture.Upgrade(image);

            result.Lost.Should().Equal(lost.Select(x => Rows + "/" + x));
            foreach (var id in lost) result.Errors.Should().Contain(x => x.Contains($"(_id {id})"));
        }

        [Theory]
        [InlineData("header link past the end")]
        [InlineData("header link to another collection")]
        [InlineData("page is zeroed")]
        public void Lost_collection_page_leaves_the_other_collections_alone(string damage)
        {
            var image = new V7Image(false);
            var blocks = image.Documents(Rows).Values.ToList();
            switch (damage)
            {
                case "header link past the end": image.Set(0, image.HeaderEntry(Rows), 1_000_000u); break;
                case "header link to another collection": image.Set(0, image.HeaderEntry(Rows), image.CollectionPage("strings")); break;
                default: Array.Clear(image[image.CollectionPage(Rows)], 0, V7Image.PageSize); break;
            }

            var result = Issue2826_Fixture.Upgrade(image);

            if (damage.StartsWith("header"))
            {
                // the page of the collection has its name
                result.Lost.Should().BeEmpty();
                result.Errors.Should().HaveCount(2).And.Contain(x => x.StartsWith($"Collection `{Rows}` was read, because its page"));
                return;
            }

            result.Lost.Should().HaveCount(Corpus.Count).And.OnlyContain(x => x.StartsWith(Rows + "/"));
            foreach (var block in blocks) result.Errors.Should().Contain(x => x.Contains($" {block.Address} (_id "));
        }

        [Theory]
        [InlineData("expression")]
        [InlineData("multikey unique")]
        public void Damaged_index_definition_is_reported_and_the_documents_arrive(string damage)
        {
            var image = new V7Image(false);
            var page = image.CollectionPage(Rows);
            var index = image.Indexes(Rows).Single(x => x.Name.StartsWith("text"));
            var length = index.UniqueOffset - index.NameOffset;
            var text = damage == "expression" ? "text=" + new string('(', length - 5) : "t=$.z[*]".PadRight(length);
            System.Text.Encoding.ASCII.GetBytes(text).CopyTo(image[page], index.NameOffset);
            image[page][index.UniqueOffset] = 1;

            var result = Issue2826_Fixture.Upgrade(image);

            result.Lost.Should().BeEmpty();
            result.Errors.Should().ContainSingle().Which.Should().Contain(damage == "expression" ? "was not created" : "was imported as an index with duplicate keys");
        }

        [Fact]
        public void Truncated_file_keeps_and_reports_what_it_can()
        {
            var image = new V7Image(false);
            var bytes = image.ToArray();
            var cut = bytes.Take(bytes.Length / 2 + 100).ToArray();

            var result = Issue2826_Fixture.Upgrade(image, bytes: cut);

            result.Found.Values.Sum(x => x.Count).Should().BeGreaterThan(0);
            result.Lost.Should().NotBeEmpty();
            result.Errors.Should().Contain(x => x.Contains("The file is truncated"));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Failed_upgrade_leaves_the_source_alone_and_can_be_repeated(bool encrypted)
        {
            var image = new V7Image(encrypted);
            var good = image.ToArray();
            var page = image.Documents(Rows)[Large].Extend;
            image.Set(page, V7Image.NextPage, page);
            var bytes = image.ToArray();
            var directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "litedb-2826-" + Guid.NewGuid().ToString("n")));
            try
            {
                var path = Path.Combine(directory.FullName, "old.db");
                File.WriteAllBytes(path, bytes);
                var settings = new ConnectionString { Filename = path, Password = image.Password, Upgrade = true };

#if DEBUG || TESTING
                try
                {
                    var thread = Environment.CurrentManagedThreadId; // other upgrades may run at the same time
                    RebuildService.SimulateBuildFailure = () => { if (Environment.CurrentManagedThreadId == thread) throw new IOException("injected"); };

                    for (var i = 0; i < 2; i++)
                    {
                        Action open = () => new LiteDatabase(settings).Dispose();
                        open.Should().Throw<IOException>().Which.Message.Should().Be("injected");
                        directory.GetFiles().Select(x => x.Name).Should().Equal("old.db");
                        File.ReadAllBytes(path).Should().Equal(bytes);
                    }
                }
                finally
                {
                    RebuildService.SimulateBuildFailure = null;
                }
#endif

                File.WriteAllBytes(path, good);
                using (var db = new LiteDatabase(settings)) db.GetCollection(Rows).Count().Should().Be(Corpus.Count);
            }
            finally
            {
                directory.Delete(true);
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Interrupted_v4_write_is_undone_from_the_journal(bool encrypted)
        {
            var image = new V7Image(encrypted);
            var block = image.Documents(Rows)[Large];
            var node = image.Chain(image.Indexes(Rows)[0])[3];

            // v4 first appends the original pages (never encrypted), then sets the flag and overwrites them in place
            var touched = new[] { node.Page, block.Extend, block.Page, 0u }.Distinct().OrderByDescending(x => x);
            var journal = touched.Select(x => image[x].ToArray()).ToArray();
            image[0][V7Image.PageSize - 1] = 1;
            Array.Clear(image[node.Page], 0, V7Image.PageSize);
            Array.Clear(image[block.Page], 100, 3000);
            image.Set(block.Extend, V7Image.NextPage, 1_000_000u);
            image.Set(0, image.HeaderEntry(Rows), 1_000_000u);

            var result = Issue2826_Fixture.Upgrade(image, bytes: image.ToArray(journal));

            result.Lost.Should().BeEmpty();
            result.Errors.Should().BeEmpty();
        }

        [Fact]
        public void Pages_past_4_GB_are_read_from_their_position()
        {
            const uint pageID = 1_048_576 + 7;
            var image = new V7Image(false);
            var page = new byte[V7Image.PageSize];
            BitConverter.GetBytes(pageID).CopyTo(page, 0);
            page[4] = 5;
            page[V7Image.ItemCount] = 1;
            page[25] = 42;
            BitConverter.GetBytes(pageID).CopyTo(image[0], 25 + 27 + 1 + 2 + 4);

            using (var stream = new SparseStream((pageID + 1L) * V7Image.PageSize))
            {
                stream.Pages[0] = image[0];
                stream.Pages[pageID] = page;
                using (var reader = new PageReaderV7(stream, null))
                {
                    reader.ReadPage(pageID, out var error).Data.Should().Equal(42);
                    error.Should().BeNull();
                    reader.ReadPage(pageID + 1, out error).Should().BeNull();
                    error.Should().Contain("past the end");
                }
            }
        }

        private sealed class SparseStream : Stream
        {
            public readonly Dictionary<long, byte[]> Pages = new Dictionary<long, byte[]>();

            public SparseStream(long length) { this.Length = length; }

            public override long Length { get; }
            public override long Position { get; set; }
            public override bool CanRead => true;
            public override bool CanSeek => true;
            public override bool CanWrite => false;

            public override int Read(byte[] buffer, int offset, int count)
            {
                count = (int)Math.Min(count, V7Image.PageSize - this.Position % V7Image.PageSize);
                if (Pages.TryGetValue(this.Position / V7Image.PageSize, out var page))
                    Array.Copy(page, this.Position % V7Image.PageSize, buffer, offset, count);
                else
                    Array.Clear(buffer, offset, count);
                this.Position += count;
                return count;
            }

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override void Flush() { }
        }
    }
}
