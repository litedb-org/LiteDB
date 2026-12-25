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
            public int Number;
            public V7Builder.Entry Entry;
        }

        [Theory]
        [InlineData(1, 2000)]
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
                    rows.AddRange(builder.Add(name, docs).Select((x, i) => new Row { Collection = name, Number = i + 1, Entry = x }));
                }

                builder.Build();

                var pages = builder.ToArray().Length / V7Image.PageSize;
                var damages = Enumerable.Range(0, random.Next(1, 4)).Select(_ => Damage(builder, rows, pages, random)).ToList();

                // a key and an _id that are damaged in the same way are no longer damage that anyone can see
                if (rows.Any(x => damages.Any(d => d.StartsWith($"key {x.Collection}/{x.Number} = ") && damages.Contains("_id in " + d.Substring(4))))) continue;

                // the same if two links of the same kind are exchanged
                if (IsExchange(damages, "entry ") || IsExchange(damages, "extend link ")) continue;

                var context = "seed " + seed + ": " + string.Join("; ", damages);
                var errors = new List<FileReaderError>();
                var found = new HashSet<Row>();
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
                            var ids = new HashSet<BsonValue>();

                            foreach (var doc in reader.GetDocuments(name))
                            {
                                // an entry whose key and content both name the same wrong document is a repeated key, not a broken link
                                var isRepeated = rows.Any(x => damages.Contains($"key {x.Collection}/{x.Number} = {doc["_id"]}") &&
                                    damages.Any(d => (d.StartsWith($"entry {x.Collection}/{x.Number} leads to ") || d.StartsWith($"extend link {x.Collection}/{x.Number} leads to ")) && d.EndsWith($"/{doc["_id"]}")));

                                var isSecond = ids.Add(doc["_id"]) == false && isRepeated == false;

                                var row = rows.Single(x => x.Collection == doc["from"].AsString && x.Number == doc["number"].AsInt32);

                                doc["data"].AsBinary.Should().Equal(Document(row.Collection, row.Number, doc["data"].AsBinary.Length)["data"].AsBinary, context);

                                if (isSecond)
                                {
                                    repeated.Add(doc["_id"]);

                                    // the upgrade keeps the first document
                                    (name == row.Collection && doc["_id"] == row.Number).Should().BeFalse("{0}/{1} must come before a damaged document with its _id ({2})", name, row.Number, context);
                                }

                                // found under another name or _id, it must be in a report
                                if (name != row.Collection || doc["_id"] != row.Number)
                                {
                                    moved.Add((row, name, doc["_id"]));
                                }

                                if (name == row.Collection) found.Add(row).Should().BeTrue("{0}/{1} must be returned once ({2})", name, row.Number, context);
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
                foreach (var (row, name, id) in moved)
                {
                    errors.Should().Contain(x => IsAbout(x, row, id) || (x.Collection == name && x.Message.Contains("only one index entry leads to their pages")), "{0}/{1} was read as {2}/{3} ({4})", row.Collection, row.Number, name, id, context);
                }

                foreach (var row in rows.Where(x => found.Contains(x) == false))
                {
                    lostDocuments++;

                    errors.Should().Contain(x => IsAbout(x, row, row.Number) || x.Message.StartsWith("v4 counted ") || x.Message.StartsWith("Collection `"),
                        "{0}/{1} is lost at {2} ({3})", row.Collection, row.Number, row.Entry.Address, context);
                }
            }

            lostDocuments.Should().BeGreaterThan(count / 10, "the damage must reach documents");
        }

        private static bool IsExchange(List<string> damages, string link) => damages.Where(x => x.StartsWith(link)).Any(x =>
        {
            var ends = x.Substring(link.Length).Split(new[] { " leads to " }, StringSplitOptions.None);

            return ends[0] != ends[1] && damages.Contains($"{link}{ends[1]} leads to {ends[0]}");
        });

        private static bool IsAbout(FileReaderError error, Row row, BsonValue id) =>
            error.Message.Contains(row.Entry.Address + " ") || error.Message.Contains(row.Entry.Address + ":") || error.Message.Contains($"_id {id}") ||
            error.Message.StartsWith($"Page {row.Entry.Page} cannot") || error.Message.StartsWith($"Data page {row.Entry.Page} ");

        private static BsonDocument Document(string name, int number, int size) => new BsonDocument
        {
            ["_id"] = number,
            ["from"] = name,
            ["number"] = number,
            ["data"] = Enumerable.Repeat((byte)(name[0] * 8 + number), size).ToArray()
        };

        private static string Damage(V7Builder builder, List<Row> rows, int pages, Random random)
        {
            var row = rows[random.Next(rows.Count)];
            var other = rows[random.Next(rows.Count)];
            var entry = row.Entry;
            var place = row.Collection + "/" + row.Number;

            switch (random.Next(9))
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
                default:
                    var length = (ushort)random.Next(8);
                    builder.Set(entry.NodePage, entry.LinkOffset - 7, length);
                    return $"key length {place} = {length}";
            }
        }
    }
}
