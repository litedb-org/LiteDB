using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using Xunit;

namespace LiteDB.Tests.Issues
{
    /// <summary>
    /// Random damage of page links, ids, types, keys, lengths, counts and whole pages. Whatever is hit, the reader ends, returns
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

                    // a warning about a document that was read is no report of a loss
                    var reports = result.Errors.Where(x => x.Contains(" was read") == false && x.Contains(" names itself ") == false);

                    // if both the page of a document and its index entry are gone, only the count can tell
                    var isOverwritten = damages.Any(x => x.StartsWith($"page {block.Page} "));

                    reports.Should().Contain(x =>
                        x.Contains($"(_id {id})") || x.Contains($" {block.Address} ") || x.Contains($" {block.Address}:") ||
                        x.StartsWith($"Page {block.Page} cannot be read") || x.StartsWith($"Data page {block.Page} ") ||
                        (isOverwritten && (x.Contains($" documents in collection `{name[0]}`, and ") || x.StartsWith($"Collection `{name[0]}` cannot be read"))),
                        "{0} is lost at {1} ({2}): {3}", lost, block.Address, context, string.Join(" | ", result.Errors.Take(20)));
                }

                lostDocuments += result.Lost.Count;
            }

            lostDocuments.Should().BeGreaterThan(count, "the damage must reach documents");
        }

        [Theory]
        [InlineData(1, 60)]
        public void One_damage_loses_only_what_it_overwrites(int firstSeed, int count)
        {
            for (var seed = firstSeed; seed < firstSeed + count; seed++)
            {
                var image = new V7Image(false);
                var documents = Corpus.Collections.ToDictionary(x => x, image.Documents);
                var chains = documents.SelectMany(c => c.Value.Where(x => x.Value.Extend != V7Image.None)
                    .Select(x => new { Name = c.Key + "/" + x.Key, Pages = image.ExtendChain(x.Value) })).ToList();
                var types = Enumerable.Range(0, image.PageCount).Select(x => image.Type((uint)x)).ToArray();

                var damage = Damage(image, new Random(seed));
                var page = uint.Parse(damage.Split(' ')[1]);
                var isLink = damage.Contains(" link at ") || damage.Contains(" names itself ") || damage.Contains(" byte ") || (types[page] == 2 && damage.Contains(" has type "));

                var allowed =
                    types[page] == 3 || (types[page] == 2 && isLink) ? new List<string>() :
                    types[page] == 2 ? Corpus.Collections.Where(x => image.CollectionPage(x) == page).SelectMany(x => documents[x].Keys.Select(i => x + "/" + i)).ToList() :
                    types[page] == 4 ? documents.SelectMany(c => c.Value.Where(x => x.Value.Page == page).Select(x => c.Key + "/" + x.Key)).ToList() :
                    types[page] == 5 ? chains.Where(x => x.Pages.Contains(page)).Select(x => x.Name).ToList() :
                    null; // a wrong link in the header can lose a collection

                var lost = Issue2826_Fixture.Read(image).Lost;

                if (allowed != null) lost.Should().BeSubsetOf(allowed, "seed {0}: {1}", seed, damage);
                if (damage.Contains(" names itself ")) lost.Should().BeEmpty("seed {0}: {1}", seed, damage);
            }
        }

        private static string Damage(V7Image image, Random random)
        {
            while (true)
            {
                // most pages are extend pages: choose the type first
                var type = random.Next(10) == 0 ? 1 : random.Next(2, 6);
                var pages = Enumerable.Range(0, image.PageCount).Select(x => (uint)x).Where(x => image.Type(x) == type).ToList();

                if (pages.Count == 0) continue;

                var page = pages[random.Next(pages.Count)];
                var place = "page " + page + " (type " + type + ")";

                switch (type == 1 ? 9 : random.Next(12))
                {
                    case 0:
                        Array.Clear(image[page], 0, V7Image.PageSize);
                        return place + " zeroed";
                    case 1 when type != 2:
                        var count = (ushort)random.Next(random.Next(2) == 0 ? ushort.MaxValue : image.UInt16(page, V7Image.ItemCount) + 1);
                        image.Set(page, V7Image.ItemCount, count);
                        return place + " item count " + count;
                    case 2:
                        var id = (uint)random.Next(image.PageCount);
                        image.Set(page, 0, id);
                        return place + " names itself " + id;
                    case 3:
                        image[page][4] = (byte)random.Next(12);
                        return place + " has type " + image[page][4];
                }

                try
                {
                    var bytes = Bytes(image, page, type);

                    if (bytes.Count > 0 && random.Next(4) == 0)
                    {
                        var offset = bytes[random.Next(bytes.Count)];
                        image[page][offset] = (byte)random.Next(256);
                        return place + " byte " + offset + " = " + image[page][offset];
                    }

                    var links = Links(image, page, type);

                    if (links.Count == 0) continue;

                    var link = links[random.Next(links.Count)];
                    var target =
                        random.Next(6) == 0 ? V7Image.None :
                        random.Next(6) == 0 ? (uint)random.Next() :
                        random.Next(6) == 0 ? page :
                        (uint)random.Next(image.PageCount);
                    image.Set(page, link, target);
                    return place + " link at " + link + " = " + target;
                }
                catch (Exception)
                {
                    // a page damaged before has no structure to pick a link from
                }
            }
        }

        /// <summary>Offsets of page ids</summary>
        private static List<int> Links(V7Image image, uint page, int type)
        {
            switch (type)
            {
                case 1:
                    return Corpus.Collections.Select(image.HeaderEntry).Concat(new[] { 25 + 27 + 1 + 2 + 4 }).ToList();
                case 2:
                    var name = Corpus.Collections.Single(x => image.CollectionPage(x) == page);
                    return image.Indexes(name).SelectMany(x => new[] { x.HeadOffset, x.TailOffset }).ToList();
                case 3:
                    return image.Nodes(page).SelectMany(x => new[] { x.DataBlockOffset, x.NextOffset(), x.PrevOffset(), x.NextOffset(x.Levels - 1) }).ToList();
                case 4:
                    return image.Blocks(page).Select(x => x.ExtendOffset).ToList();
                default:
                    return new List<int> { V7Image.NextPage, V7Image.PrevPage };
            }
        }

        /// <summary>Offsets of indexes, counts, keys and lengths</summary>
        private static List<int> Bytes(V7Image image, uint page, int type)
        {
            switch (type)
            {
                case 3:
                    return image.Nodes(page).SelectMany(x => new[] { x.Offset, x.Offset + 2, x.Offset + 16, x.DataBlockOffset - 1, x.DataBlockOffset + 4, x.NextOffset() + 4 }).ToList();
                case 4:
                    return image.Blocks(page).SelectMany(x => new[] { x.ExtendOffset - 2, x.DataOffset - 2, x.DataOffset - 1 }).ToList();
                default:
                    return new List<int>();
            }
        }
    }
}
