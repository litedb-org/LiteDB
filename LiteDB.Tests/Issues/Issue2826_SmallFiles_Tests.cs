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
    /// Random damage of files that make it hard to tell documents apart: small collections without other indexes, with the
    /// same ids in each, and data pages with one document.
    /// </summary>
    public class Issue2826_SmallFiles_Tests
    {
        private sealed class Row
        {
            public string Collection;
            public int CollectionPage;
            public int Number;
            public V7Builder.Entry Entry;
        }

        [Theory]
        [InlineData(1, 2000)]
        [InlineData(43007418, 1)]
        [InlineData(74002660, 1)]
        [InlineData(93014828, 1)]
        public void No_document_changes_its_place_or_content_without_a_report(int firstSeed, int count)
        {
            var lostDocuments = 0;

            for (var seed = firstSeed; seed < firstSeed + count; seed++)
            {
                var random = new Random(seed);
                var builder = new V7Builder();
                var rows = new List<Row>();

                foreach (var name in new[] { "aa", "bb", "cc" }.Take(random.Next(1, 4)))
                {
                    var size = new[] { 0, 20, 2500, 9000 }[random.Next(4)];
                    var docs = Enumerable.Range(1, random.Next(1, 7)).Select(i => Document(name, i, size)).ToArray();
                    rows.AddRange(builder.Add(name, docs).Select((x, i) => new Row { Collection = name, CollectionPage = name[0] - 'a' + 2, Number = i + 1, Entry = x }));
                }

                builder.Build();

                var pages = builder.ToArray().Length / V7Image.PageSize;
                var damages = Enumerable.Range(0, random.Next(1, 4)).Select(_ => Damage(builder, rows, pages, random)).ToList();

                // at the end, because the other damages need the places of the pages
                if (random.Next(10) == 0) damages.Add(ExchangePages(builder, (uint)random.Next(2, pages), (uint)random.Next(2, pages)));

                // a key and an _id that are damaged in the same way are no longer damage that anyone can see
                if (rows.Any(x => damages.Any(d => d.StartsWith($"key {x.Collection}/{x.Number} = ") && damages.Contains("_id in " + d.Substring(4))))) continue;

                // the same if an entry leads to a document whose _id is changed to the key of this entry
                if (rows.Any(x => rows.Any(y => damages.Contains($"_id in {x.Collection}/{x.Number} = {y.Number}") && damages.Contains($"entry {x.Collection}/{y.Number} leads to {x.Collection}/{x.Number}")))) continue;

                // the same if links of the same kind are exchanged
                if (IsExchange(damages, "entry ") || IsExchange(damages, "extend link ")) continue;

                var context = "seed " + seed + ": " + string.Join("; ", damages);
                var errors = new List<FileReaderError>();
                var found = new HashSet<Row>();
                var mixed = new List<Row>();
                var moved = new List<(Row Row, string Name, BsonValue Id)>();
                var repeated = new List<BsonValue>();

                try
                {
                    using (var stream = new MemoryStream(builder.ToArray()))
                    using (var reader = new FileReaderV7(new EngineSettings { DataStream = stream }, errors))
                    {
                        reader.Open();

                        foreach (var name in reader.GetCollections())
                        {
                            var source = GetSource(name, rows, errors);
                            var ids = new HashSet<BsonValue>();

                            foreach (var doc in reader.GetDocuments(name))
                            {
                                // an entry whose key and content both name the same wrong document is a repeated key, not a broken link
                                var isRepeated = rows.Any(x => damages.Contains($"key {x.Collection}/{x.Number} = {doc["_id"]}") &&
                                    damages.Any(d => (d.StartsWith($"entry {x.Collection}/{x.Number} leads to ") || d.StartsWith($"extend link {x.Collection}/{x.Number} leads to ")) && d.EndsWith($"/{doc["_id"]}")));

                                var isSecond = ids.Add(doc["_id"]) == false && isRepeated == false;

                                var row = rows.Single(x => x.Collection == doc["from"].AsString && x.Number == doc["number"].AsInt32);

                                // two damaged links that confirm each other: only the document that lost its pages can tell
                                if (doc["data"].AsBinary.Any(x => x != Fill(row.Collection, row.Number))) mixed.Add(row);

                                if (isSecond)
                                {
                                    repeated.Add(doc["_id"]);

                                    // the upgrade keeps the first document. If the key of its entry is damaged too, nothing tells which one is right.
                                    if (damages.Any(d => d.StartsWith($"key {name}/{row.Number} = ")) == false) (name == row.Collection && doc["_id"] == row.Number).Should().BeFalse("{0}/{1} must come before a damaged document with its _id ({2})", name, row.Number, context);
                                }

                                // found under another name or _id, it must be in a report
                                if (source != row.Collection || doc["_id"] != row.Number)
                                {
                                    moved.Add((row, name, doc["_id"]));
                                }

                                if (source == row.Collection) found.Add(row).Should().BeTrue("{0}/{1} must be returned once ({2})", name, row.Number, context);
                            }
                        }
                    }
                }
                catch (Exception ex) when (ex is Xunit.Sdk.XunitException == false)
                {
                    throw new InvalidOperationException(context, ex);
                }

                foreach (var id in repeated)
                {
                    errors.Should().Contain(x => x.Message.Contains($"_id is {id}, which another document or index entry has as well"), context);
                }

                // some reports need the whole file, so they come last
                foreach (var row in mixed)
                {
                    errors.Should().Contain(x => x.Message.Contains($"belongs to the chain of page {row.Entry.Extend}, unless the link of that page is the wrong one"), "{0}/{1} has content of another document ({2})", row.Collection, row.Number, context);
                }

                foreach (var (row, name, id) in moved)
                {
                    errors.Should().Contain(x => IsAbout(x, row, name, id) || (x.Collection == name && (x.Message.Contains("nothing but their own index entry confirms it") || x.Message.StartsWith("Collection `"))), "{0}/{1} was read as {2}/{3} ({4})", row.Collection, row.Number, name, id, context);
                }

                foreach (var row in rows.Where(x => found.Contains(x) == false))
                {
                    lostDocuments++;

                    errors.Should().Contain(x => IsAbout(x, row, row.Collection, row.Number) || x.Message.Contains($"cannot be read: page {row.CollectionPage} ") ||
                        (x.Collection != null && GetSource(x.Collection, rows, errors) == row.Collection && (x.Message.StartsWith("v4 counted ") || x.Message.StartsWith("Collection `") || x.Message.StartsWith("The page of collection `") || x.Message.Contains("nothing but their own index entry confirms it"))),
                        "{0}/{1} is lost at {2} ({3})", row.Collection, row.Number, row.Entry.Address, context);
                }
            }

            lostDocuments.Should().BeGreaterOrEqualTo(count / 10, "the damage must reach documents");
        }

        /// <summary>Two links that are exchanged, or three in a row, look like links that are right</summary>
        private static bool IsExchange(List<string> damages, string link)
        {
            var links = damages.Where(x => x.StartsWith(link))
                .Select(x => x.Substring(link.Length).Split(new[] { " leads to " }, StringSplitOptions.None))
                .Where(x => x[0] != x[1]).ToList();

            return links.Any(a => links.Any(b => a[1] == b[0] && (b[1] == a[0] || links.Any(c => b[1] == c[0]))));
        }

        /// <summary>The report names the document, and nothing about another collection counts</summary>
        private static bool IsAbout(FileReaderError error, Row row, string collection, BsonValue id) =>
            error.Message.Contains(" " + row.Entry.Address + " ") || error.Message.Contains(" " + row.Entry.Address + ":") ||
            (string.Equals(error.Collection, collection, StringComparison.OrdinalIgnoreCase) && (error.Message.Contains($"_id {id})") || error.Message.Contains($"_id {id}:"))) ||
            (error.Message.StartsWith("No data block leads to the extend pages of ") && error.Message.Split(' ', ',').Contains(row.Entry.Extend.ToString())) ||
            error.Message.Contains($" was read from extend page {row.Entry.Extend}, because ") ||
            error.Message.StartsWith($"Page {row.Entry.Page} cannot") || error.Message.StartsWith($"Data page {row.Entry.Page} ");

        private static byte Fill(string name, int number) => (byte)(name[0] * 8 + number);

        private static BsonDocument Document(string name, int number, int size) => new BsonDocument
        {
            ["_id"] = number,
            ["from"] = name,
            ["number"] = number,
            ["data"] = Enumerable.Repeat(Fill(name, number), size).ToArray()
        };

        private static string ExchangePages(V7Builder builder, uint one, uint two)
        {
            var copy = (byte[])builder[one].Clone();

            builder[two].CopyTo(builder[one], 0);
            copy.CopyTo(builder[two], 0);

            return $"pages {one} and {two} exchanged";
        }

        /// <summary>The name that the collection had before the damage, if a report tells it</summary>
        private static string GetSource(string name, List<Row> rows, List<FileReaderError> errors)
        {
            // names that differ only in case are the same
            name = name.ToLowerInvariant();

            if (rows.Any(x => x.Collection == name)) return name;

            // the names in the header and on the page can both be damaged, so the page tells which one it was
            var page = Enumerable.Range(2, 3).FirstOrDefault(p => errors.Select(x => x.Message.ToLowerInvariant()).Any(x =>
                x.StartsWith($"collection `{name}` was read, because its page {p} was found") ||
                (x.Contains($"but its page {p} names it ") && x.EndsWith($"it was copied as `{name}`"))));

            return page == 0 ? name : new string((char)('a' + page - 2), 2);
        }

        private static string Damage(V7Builder builder, List<Row> rows, int pages, Random random)
        {
            var row = rows[random.Next(rows.Count)];
            var other = rows[random.Next(rows.Count)];
            var entry = row.Entry;
            var place = row.Collection + "/" + row.Number;

            switch (random.Next(15))
            {
                case 0:
                    builder.Relink(entry, other.Entry);
                    return $"entry {place} leads to {other.Collection}/{other.Number}";
                case 1:
                    var key = (uint)random.Next(9);
                    builder.Set(entry.NodePage, entry.LinkOffset - 4, key);
                    return $"key {place} = {key}";
                case 2 when entry.Extend == V7Image.None:
                    var id = (uint)random.Next(9);
                    builder.Set(entry.Page, entry.BlockOffset + 8 + 4 + 5, id);
                    return $"_id in {place} = {id}";
                case 3:
                    var index = (ushort)random.Next(6);
                    builder.Set(entry.Page, entry.BlockOffset, index);
                    return $"block index {place} = {index}";
                case 4 when entry.Extend != V7Image.None && other.Entry.Extend != V7Image.None:
                    builder.Set(entry.Page, entry.BlockOffset + 2, other.Entry.Extend);
                    return $"extend link {place} leads to {other.Collection}/{other.Number}";
                case 5 when entry.Extend != V7Image.None && other.Entry.Extend != V7Image.None:
                    var target = other.Entry.Extend + (uint)random.Next(3);
                    builder.Set(entry.Extend, V7Image.NextPage, target);
                    return $"next extend page of {place} = {target}";
                case 6:
                    var link = (uint)random.Next(pages + 2);
                    builder.Set(entry.NodePage, entry.LinkOffset + (random.Next(2) == 0 ? 6 : 12), link);
                    return $"index link of {place} = {link}";
                case 7:
                    var page = (uint)random.Next(2, pages);
                    Array.Clear(builder[page], 0, V7Image.PageSize);
                    return $"page {page} zeroed";
                case 8 when entry.Extend != V7Image.None:
                    var back = (uint)random.Next(pages);
                    var middle = entry.Extend + (uint)random.Next(3);
                    builder.Set(middle, V7Image.PrevPage, back);
                    return $"back link of page {middle} = {back}";
                case 9:
                    var typed = (uint)random.Next(2, pages);
                    builder[typed][4] = (byte)random.Next(12);
                    return $"type of page {typed} = {builder[typed][4]}";
                case 10:
                    var counted = (uint)random.Next(2, pages);
                    var items = (ushort)random.Next(9);
                    builder.Set(counted, V7Image.ItemCount, items);
                    return $"items of page {counted} = {items}";
                case 11:
                    var size = (ushort)random.Next(random.Next(2) == 0 ? 90 : 4000);
                    builder.Set(entry.Page, entry.BlockOffset + 6, size);
                    return $"block length {place} = {size}";
                case 12:
                    var position = random.Next(101, 170);
                    builder[0][position] ^= (byte)(1 << random.Next(8));
                    return $"header byte {position} = {builder[0][position]}";
                case 13:
                    var collection = (uint)random.Next(2, 2 + rows.Select(x => x.Collection).Distinct().Count());
                    var offset = random.Next(25, 90);
                    builder[collection][offset] ^= (byte)(1 << random.Next(8));
                    return $"byte {offset} of page {collection} = {builder[collection][offset]}";
                default:
                    var length = (ushort)random.Next(8);
                    builder.Set(entry.NodePage, entry.LinkOffset - 7, length);
                    return $"key length {place} = {length}";
            }
        }
    }
}
