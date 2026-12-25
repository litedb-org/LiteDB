using System;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Tests.Engine;
using LiteDB.Vector;
using Xunit;
using static LiteDB.Constants;

namespace LiteDB.Tests.Issues
{
    /// <summary>Damaged nodes of a vector index are reported like all other damage and cost no document.</summary>
    public class Issue2953_Vectors_Tests
    {
        private const int COUNT = 12;

        /// <summary>The data block, the level count and the first level: a count and its links.</summary>
        private const int LEVEL_ZERO = PageAddress.SIZE + 1;

        private static readonly int VectorOffset = VectorIndexNode.GetLength(0, out _) - 2;

        [Theory]
        [InlineData("next block", 3000)]
        [InlineData("block length", 3000)]
        [InlineData("address", 3000)]
        [InlineData("dimensions", 4)]
        public void A_vector_that_cannot_be_read_is_damage(string damage, int dimensions)
        {
            var bytes = Create(dimensions);
            var node = Segment(bytes, Nodes(bytes)[3]);
            var external = node.ReadPageAddress(VectorOffset + 2);
            if (damage == "next block") Segment(bytes, external).Write(PageAddress.Empty, DataBlock.P_NEXT_BLOCK);
            else if (damage == "address") node.Write(PageAddress.Empty, VectorOffset + 2);
            else if (damage == "dimensions") node.Write((ushort)3, VectorOffset);
            else
            {
                var page = Page(bytes, external.PageID);
                var length = BasePage.CalcLengthAddr(external.Index);
                page.Write((ushort)(page.ReadUInt16(length) - 2), length);
            }
            using var file = new TempFile();
            using var backup = new Issue2953_Tests.BackupFile(file.Filename);
            File.WriteAllBytes(file.Filename, bytes);

            for (var i = 0; i < 2; i++)
            {
                using var db = Issue2953_Tests.Open(file.Filename, null, ConnectionType.Direct);
                Issue2953_Tests.AssertDamage(Record.Exception(() => Nearest(db, 1, dimensions)));
            }

            File.ReadAllBytes(file.Filename)[HeaderPage.P_INVALID_DATAFILE_STATE].Should().Be(1);

            using var rebuilt = Issue2953_Tests.Open(file.Filename, null, ConnectionType.Direct, autoRebuild: true);
            for (var id = 1; id <= COUNT; id++) Nearest(rebuilt, id, dimensions).Should().HaveCount(COUNT).And.StartWith(id);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void A_repeated_link_does_not_stop_a_delete(bool toItself)
        {
            var bytes = Create(4);
            var address = Nodes(bytes).First(x => Segment(bytes, x)[LEVEL_ZERO] < VectorIndexNode.MaxNeighborsPerLevel);
            var node = Segment(bytes, address);
            var count = node[LEVEL_ZERO]++;
            node.Write(toItself ? address : node.ReadPageAddress(LEVEL_ZERO + 1), LEVEL_ZERO + 1 + count * PageAddress.SIZE);
            using var file = new TempFile();
            File.WriteAllBytes(file.Filename, bytes);

            using var db = Issue2953_Tests.Open(file.Filename, null, ConnectionType.Direct);
            var rows = db.GetCollection("a");
            for (var id = 1; id < COUNT; id++)
            {
                rows.Delete(id).Should().BeTrue();
                Nearest(db, COUNT, 4).Should().HaveCount(COUNT - id).And.StartWith(COUNT);
            }
        }

        private static int[] Nearest(LiteDatabase db, int id, int dimensions) => db.GetCollection("a").Query()
            .TopKNear("$.v", Vector(id, dimensions), COUNT).ToArray().Select(x => x["_id"].AsInt32).ToArray();

        private static float[] Vector(int id, int dimensions) => Enumerable.Range(0, dimensions).Select(x => (float)((id * 31 + x * 7) % 97)).ToArray();

        private static byte[] Create(int dimensions) => Issue2953_Reports_Tests.Legacy(db =>
        {
            var rows = db.GetCollection("a");
            rows.EnsureIndex("v", "$.v", new VectorIndexOptions((ushort)dimensions, VectorDistanceMetric.Euclidean));
            rows.Insert(Enumerable.Range(1, COUNT).Select(x => new BsonDocument { ["_id"] = x, ["v"] = new BsonVector(Vector(x, dimensions)) }));
        }, Collation.Default);

        private static BufferSlice Page(byte[] bytes, uint pageID) => new BufferSlice(bytes, (int)pageID * PAGE_SIZE, PAGE_SIZE);

        private static BufferSlice Segment(byte[] bytes, PageAddress address)
        {
            var page = Page(bytes, address.PageID);
            return page.Slice(page.ReadUInt16(BasePage.CalcPositionAddr(address.Index)), page.ReadUInt16(BasePage.CalcLengthAddr(address.Index)));
        }

        private static PageAddress[] Nodes(byte[] bytes) => Enumerable.Range(0, bytes.Length / PAGE_SIZE)
            .Where(x => Page(bytes, (uint)x)[BasePage.P_PAGE_TYPE] == (byte)PageType.VectorIndex)
            .SelectMany(x => Enumerable.Range(0, Page(bytes, (uint)x)[BasePage.P_HIGHEST_INDEX] + 1).Select(i => new PageAddress((uint)x, (byte)i)))
            .ToArray();
    }
}
