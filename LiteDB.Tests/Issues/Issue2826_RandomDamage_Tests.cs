using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using Xunit;

namespace LiteDB.Tests.Issues
{
    /// <summary>
    /// Random damage of page links, lengths, counts and whole pages. Whatever is hit, the reader ends, returns
    /// only unchanged documents in their own collection, and has a report for every document it did not return.
    /// </summary>
    public class Issue2826_RandomDamage_Tests
    {
        [Theory]
        [InlineData(1, 60, false)]
        [InlineData(1000, 60, false)]
        [InlineData(2000, 40, true)]
        public void Every_document_arrives_or_is_reported(int firstSeed, int count, bool encrypted)
        {
            var lostDocuments = 0;

            for (var seed = firstSeed; seed < firstSeed + count; seed++)
            {
                var image = new V7Image(encrypted);
                var documents = Corpus.Collections.ToDictionary(x => x, image.Documents);
                var random = new Random(seed);
                var damages = Enumerable.Range(0, random.Next(1, 5)).Select(_ => Damage(image, random)).ToList();
                var context = "seed " + seed + ": " + string.Join("; ", damages);

                Issue2826_Result result;
                try
                {
                    result = Issue2826_Fixture.Read(image);
                }
                catch (Exception ex)
                {
                    throw new InvalidOperationException(context, ex);
                }

                foreach (var lost in result.Lost)
                {
                    var name = lost.Split('/');
                    var number = int.Parse(name[1]);
                    var block = documents[name[0]][number];
                    var id = Corpus.Id(name[0], number);

                    result.Errors.Should().Contain(x =>
                        x.Contains($"(_id {id})") || x.Contains($" at {block.Address} ") || x.Contains($" at {block.Address}:") ||
                        x.StartsWith($"Page {block.Page} ") || x.StartsWith($"Data page {block.Page} "),
                        "{0} is lost at {1} ({2})", lost, block.Address, context);
                }

                lostDocuments += result.Lost.Count;
            }

            lostDocuments.Should().BeGreaterThan(count, "the damage must reach documents");
        }

        private static string Damage(V7Image image, Random random)
        {
            while (true)
            {
                var page = (uint)random.Next(2, image.PageCount);
                var type = image.Type(page);

                if (random.Next(8) == 0)
                {
                    Array.Clear(image[page], 0, V7Image.PageSize);
                    return $"page {page} (type {type}) zeroed";
                }

                if (random.Next(8) == 0 && type != 2)
                {
                    image.Set(page, V7Image.ItemCount, (ushort)random.Next(ushort.MaxValue));
                    return $"page {page} (type {type}) item count";
                }

                // a page damaged before has no structure to pick a link from
                List<int> links;
                try
                {
                    links = Links(image, page, type);
                }
                catch (Exception)
                {
                    continue;
                }

                if (links.Count == 0) continue;

                var offset = links[random.Next(links.Count)];
                var target =
                    random.Next(6) == 0 ? V7Image.None :
                    random.Next(6) == 0 ? (uint)random.Next() :
                    random.Next(6) == 0 ? page :
                    (uint)random.Next(image.PageCount);
                image.Set(page, offset, target);
                return $"page {page} (type {type}) offset {offset} = {target}";
            }
        }

        private static List<int> Links(V7Image image, uint page, byte type)
        {
            switch (type)
            {
                case 2:
                    var name = Corpus.Collections.Single(x => image.CollectionPage(x) == page);
                    return image.Indexes(name).SelectMany(x => new[] { x.HeadOffset, x.TailOffset }).ToList();
                case 3:
                    return image.Nodes(page).SelectMany(x => new[] { x.DataBlockOffset, x.NextOffset(), x.PrevOffset(), x.NextOffset(x.Levels - 1) }).ToList();
                case 4:
                    return image.Blocks(page).SelectMany(x => new[] { x.ExtendOffset, x.DataOffset - 2 }).ToList();
                case 5:
                    return new List<int> { V7Image.NextPage, V7Image.PrevPage };
                default:
                    return new List<int>();
            }
        }
    }
}
