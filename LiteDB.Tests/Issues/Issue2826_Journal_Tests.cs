using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using Xunit;

namespace LiteDB.Tests.Issues
{
    /// <summary>
    /// v4 copies pages behind the last one before it overwrites them. Damage of the copies, or a write that v4 itself does not undo,
    /// must not give the content of an unfinished write without a report.
    /// </summary>
    public class Issue2826_Journal_Tests
    {
        private const string Rows = "integers";
        private const uint Nowhere = 1_000_000u;

        /// <summary>
        /// v4 stopped while it overwrote pages. Returns the original pages, sorted as v4 does it.
        /// </summary>
        private static List<byte[]> Interrupt(V7Image image, bool hasFlag)
        {
            var row = image.Documents(Rows)[117];
            var entry = image.Chain(image.Indexes(Rows)[0])[3];
            var pages = new[] { entry.Page, row.Extend, row.Page, 0u }.Distinct().OrderByDescending(x => x).ToList();
            var journal = pages.Select(x => image[x].ToArray()).ToList();

            if (hasFlag) image[0][V7Image.PageSize - 1] = 1;
            Array.Clear(image[entry.Page], 0, V7Image.PageSize);
            Array.Clear(image[row.Page], 100, 3000);

            return journal;
        }

        [Theory]
        [InlineData("empty", false)]
        [InlineData("empty", true)]
        [InlineData("wrong id", false)]
        [InlineData("too high id", false)]
        [InlineData("cut", false)]
        [InlineData("cut", true)]
        [InlineData("missing", false)]
        public void Damaged_copy_in_the_journal_is_reported(string damage, bool encrypted)
        {
            var image = new V7Image(encrypted);
            var journal = Interrupt(image, true);
            var place = image.PageCount + 1;

            if (damage == "empty") Array.Clear(journal[1], 0, V7Image.PageSize);
            if (damage == "wrong id") BitConverter.GetBytes(2u).CopyTo(journal[1], 0);
            if (damage == "too high id") BitConverter.GetBytes(Nowhere).CopyTo(journal[1], 0);
            if (damage == "cut") journal.RemoveRange(2, journal.Count - 2);
            if (damage == "missing") journal.Clear();

            var result = Issue2826_Fixture.Upgrade(image, bytes: image.ToArray(journal.ToArray()));

            result.Errors.Should().ContainSingle(x => x.StartsWith("A write of v4 did not finish"))
                .Which.Should().Contain(damage == "cut" || damage == "missing" ? "the last ones are missing" : $"1 of them cannot be used, at {place}");
        }

        /// <summary>
        /// The first copy names a page that the write added, so its number or that of the last page is wrong
        /// </summary>
        [Fact]
        public void Copy_with_the_number_of_a_new_page_is_reported()
        {
            var image = new V7Image(false);
            var journal = Interrupt(image, true);
            var last = image.PageCount - 1;

            BitConverter.GetBytes(last).CopyTo(journal[0], 0);
            BitConverter.GetBytes(last - 1).CopyTo(journal[journal.Count - 1], 59);

            var result = Issue2826_Fixture.Upgrade(image, bytes: image.ToArray(journal.ToArray()));

            result.Errors.Should().ContainSingle(x => x.StartsWith("A write of v4 did not finish"))
                .Which.Should().Contain($"names {last - 1} as the last page, but there are copies of {last} as well");
        }

        /// <summary>
        /// 4.1.4 writes the pages in any order, so the header with the flag can be the last one
        /// </summary>
        [Theory]
        [InlineData(false, 0)]
        [InlineData(true, 0)]
        [InlineData(false, 3)]
        [InlineData(false, 4)]
        public void Write_that_did_not_get_to_the_header_is_undone(bool encrypted, int newPages)
        {
            var image = new V7Image(encrypted);
            var journal = Interrupt(image, false);

            // the write adds pages, so its journal starts behind them
            for (var i = 0; i < newPages; i++) journal.Insert(0, new byte[V7Image.PageSize]);
            if (newPages > 0) BitConverter.GetBytes(image.PageCount).CopyTo(journal[0], 0);

            // the rest of an older journal, which also ends with the header
            if (newPages == 4)
            {
                Array.Copy(journal[newPages], 0, journal[1], 0, 25);
                journal[2] = image[0].ToArray();
            }

            var result = Issue2826_Fixture.Upgrade(image, bytes: image.ToArray(journal.ToArray()));

            result.Lost.Should().BeEmpty();
            result.Errors.Should().ContainSingle().Which.Should().StartWith("A write of v4 did not finish, and v4 itself does not notice this one. It was undone");
        }

        /// <summary>
        /// The copies in front of the damage must not be taken for the rest of an older journal
        /// </summary>
        [Theory]
        [InlineData("hole of two pages")]
        [InlineData("header written over another copy")]
        [InlineData("two copies exchanged")]
        public void Damaged_copy_does_not_hide_the_ones_in_front_of_it(string damage)
        {
            var image = new V7Image(false);
            var pages = image.Chain(image.Indexes(Rows)[0]).Select(x => x.Page).Distinct().Concat(image.Documents(Rows).Values.Select(x => x.Page).Distinct().Take(3))
                .OrderByDescending(x => x).Take(5).Concat(new[] { 0u }).ToList();
            var journal = pages.Select(x => image[x].ToArray()).ToList();

            pages.Should().HaveCount(6);
            Array.Clear(image[pages[0]], 100, 3000);
            if (damage == "hole of two pages") journal[2] = journal[3] = new byte[V7Image.PageSize];
            if (damage == "header written over another copy") journal[2] = journal[5].ToArray();
            if (damage == "two copies exchanged") (journal[1], journal[3]) = (journal[3], journal[1]);

            var result = Issue2826_Fixture.Upgrade(image, bytes: image.ToArray(journal.ToArray()));

            result.Lost.Should().BeEmpty();
            result.Errors.Should().ContainSingle(x => x.StartsWith("A write of v4 did not finish, and v4 itself does not notice this one. It was undone") && x.EndsWith($"The pages are {pages[0]}"));
            result.Errors.Should().HaveCount(damage == "two copies exchanged" ? 1 : 2);
        }

        /// <summary>
        /// The copy of a page hides what is at its place, and that can be the content of another page
        /// </summary>
        [Fact]
        public void Page_at_the_place_of_a_copied_one_is_found()
        {
            var image = new V7Image(false);
            var copied = image.Documents(Rows)[117].Page;
            var other = image.Documents("strings")[5].Page;
            var journal = Interrupt(image, true);
            var content = image[other].ToArray();
            image[copied].CopyTo(image[other], 0);
            content.CopyTo(image[copied], 0);

            Issue2826_Fixture.Upgrade(image, bytes: image.ToArray(journal.ToArray())).Lost.Should().BeEmpty();
        }

        /// <summary>
        /// v4 stopped before it cut the copies of a finished write, and then again while it made the next copies
        /// </summary>
        [Fact]
        public void Unfinished_copies_behind_a_finished_write_are_no_doubt()
        {
            var image = new V7Image(false);
            var journal = Interrupt(new V7Image(false), true);
            var header = image[0].ToArray();
            image.Set(0, 53, (ushort)(image.UInt16(0, 53) + 1));
            journal[1] = journal[0].ToArray();
            Array.Clear(journal[1], 100, 200);
            journal[2] = header;

            var result = Issue2826_Fixture.Upgrade(image, bytes: image.ToArray(journal.Take(3).Concat(new[] { new byte[V7Image.PageSize] }).ToArray()));

            result.Lost.Should().BeEmpty();
            result.Errors.Should().BeEmpty();
        }

        [Theory]
        [InlineData("bit in the header")]
        [InlineData("bit in its copy")]
        [InlineData("header with another number of writes")]
        [InlineData("bit in the number of the last page: too low")]
        [InlineData("bit in the number of the last page: too high")]
        [InlineData("copy with another number of writes")]
        [InlineData("empty copy")]
        [InlineData("no copy")]
        public void Damaged_header_does_not_hide_an_unfinished_write(string damage)
        {
            var image = new V7Image(false);
            var journal = Interrupt(image, false);

            // free pages, and the number of writes
            if (damage == "bit in the header") image[0][55] ^= 1;
            if (damage == "bit in its copy") journal.Last()[55] ^= 1;
            if (damage.EndsWith("too low")) image.Set(0, 59, (uint)image.PageCount - 3);
            if (damage.EndsWith("too high")) image.Set(0, 59, (uint)image.PageCount);
            if (damage == "header with another number of writes") image[0][53] ^= 4;
            if (damage == "copy with another number of writes") journal.Last()[53] ^= 4;
            if (damage == "empty copy") Array.Clear(journal.Last(), 0, V7Image.PageSize);
            if (damage == "no copy") journal.RemoveAt(journal.Count - 1);

            var result = Issue2826_Fixture.Upgrade(image, bytes: image.ToArray(journal.ToArray()));

            if (damage.StartsWith("bit"))
            {
                result.Lost.Should().BeEmpty();
                result.Errors.Should().ContainSingle().Which.Should().StartWith("A write of v4 did not finish, and v4 itself does not notice this one. It was undone");
            }
            else
            {
                result.Errors.Should().ContainSingle(x => x.StartsWith("Behind the last page are copies that v4 makes before it writes, and nothing tells if that write finished"));
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Copies_are_found_without_the_number_of_the_last_page(bool hasFlag)
        {
            var image = new V7Image(false);
            var journal = Interrupt(image, hasFlag);
            image.Set(0, 59, Nowhere);

            var result = Issue2826_Fixture.Upgrade(image, bytes: image.ToArray(journal.ToArray()));

            result.Lost.Should().BeEmpty();
            result.Errors.Should().ContainSingle().Which.Should().StartWith(hasFlag ? $"The header names {Nowhere} as the last page, but the file has " : "A write of v4 did not finish, and v4 itself does not notice this one. It was undone");
        }

        [Fact]
        public void Copy_in_front_of_the_first_one_is_reported()
        {
            var image = new V7Image(false);
            var journal = Interrupt(image, true);
            image.Set(0, 59, (uint)image.PageCount);

            var result = Issue2826_Fixture.Upgrade(image, bytes: image.ToArray(journal.ToArray()));

            result.Errors.Should().Contain(x => x.StartsWith($"The header names {image.PageCount} as the last page, but in front of it are 1 page(s) that look like copies") && x.EndsWith($"They are at {image.PageCount}"));
        }

        [Fact]
        public void Other_page_at_the_place_of_a_copied_one_is_reported()
        {
            var image = new V7Image(false);
            var page = image.Documents(Rows)[117].Page;
            var journal = Interrupt(image, true);
            var other = image.Documents("strings")[5].Page;
            var copy = image[page].ToArray();
            image[other].CopyTo(image[page], 0);
            copy.CopyTo(image[other], 0);

            Issue2826_Fixture.Upgrade(image, bytes: image.ToArray(journal.ToArray())).Errors.Should().Contain(x => x.Contains("another page is at their place") && x.EndsWith($": {page}"));
        }
    }
}
