using System;
using System.Collections.Generic;
using System.IO;
using FluentAssertions;
using Xunit;

namespace LiteDB.Tests.Engine
{
    /// <summary>
    /// Connections of one process may differ in <c>legacy index scan</c>. The option decides only how a
    /// read-only connection treats a file that awaits the index migration, so on any other file no value,
    /// set or not, may keep a second connection from opening, in either order.
    /// </summary>
    public class LegacyIndexScanSharing_Tests
    {
        /// <summary>DefaultShared is one-file Shared on .NET 8+ where the platform supports it.</summary>
        public enum Mode { Direct, TwoFileShared, DefaultShared }

        private static readonly bool?[] Settings = { null, true, false };

        public static TheoryData<Mode, bool, bool> Accesses()
        {
            var data = new TheoryData<Mode, bool, bool>();
            foreach (var first in new[] { false, true })
            foreach (var second in new[] { false, true })
                data.Add(Mode.DefaultShared, first, second);
            // Two-file Shared never compares settings; each of its nine pairs takes over a second to close.
            data.Add(Mode.TwoFileShared, true, false);
            // One process opens a file in Direct mode with one access only.
            data.Add(Mode.Direct, false, false);
            data.Add(Mode.Direct, true, true);
            return data;
        }

        [Theory]
        [MemberData(nameof(Accesses))]
        public void Every_setting_opens_next_to_every_other_on_a_migrated_file(Mode mode, bool firstReadOnly, bool secondReadOnly)
        {
            using var file = LegacyIndexFixtures.Extract("indexes", null);
            using (var db = new LiteDatabase(new ConnectionString { SharedOneFile = false, Filename = file.Filename })) db.Checkpoint();

            var failures = new List<string>();
            foreach (var firstScan in Settings)
            foreach (var secondScan in Settings)
            {
                try
                {
                    using var first = Open(file.Filename, mode, firstReadOnly, firstScan);
                    Count(first).Should().Be(8);
                    using var second = Open(file.Filename, mode, secondReadOnly, secondScan);
                    Count(second).Should().Be(8);
                    Count(first).Should().Be(8);
                }
                // A platform without this mode refuses every open; the Native AOT gate must see that refusal itself.
                catch (Exception error) when (error is not PlatformNotSupportedException)
                {
                    failures.Add($"{Text(firstScan)} then {Text(secondScan)}: {error.GetType().Name} {error.Message}");
                }
            }
            failures.Should().BeEmpty();
        }

        /// <summary>On an unmigrated file an explicit false still refuses, also next to a connection that scans.</summary>
        [Theory]
        [InlineData(Mode.Direct)]
        [InlineData(Mode.TwoFileShared)]
        [InlineData(Mode.DefaultShared)]
        public void An_explicit_false_refuses_an_unmigrated_file_next_to_a_scanning_connection(Mode mode)
        {
            using var file = LegacyIndexFixtures.Extract("indexes", null);
            var before = File.ReadAllBytes(file.Filename);
            foreach (var scan in new bool?[] { null, true })
            {
                using var first = Open(file.Filename, mode, readOnly: true, legacyIndexScan: scan);
                Count(first).Should().Be(8);
                using (var second = Open(file.Filename, mode, readOnly: true, legacyIndexScan: scan == null ? true : (bool?)null))
                    Count(second).Should().Be(8);

                Action refused = () => { using var db = Open(file.Filename, mode, readOnly: true, legacyIndexScan: false); Count(db); };
                refused.Should().Throw<LiteException>().WithMessage("*requires migration*");
                Count(first).Should().Be(8);
            }
            File.ReadAllBytes(file.Filename).Should().Equal(before);
        }

        private static int Count(LiteDatabase db) => db.GetCollection("people").Count(Query.EQ("name", "a"));

        private static string Text(bool? value) => value?.ToString() ?? "unset";

        private static LiteDatabase Open(string file, Mode mode, bool readOnly, bool? legacyIndexScan)
        {
            var connection = new ConnectionString
            {
                Filename = file, ReadOnly = readOnly, Connection = mode == Mode.Direct ? ConnectionType.Direct : ConnectionType.Shared
            };
            if (mode == Mode.TwoFileShared) connection.SharedOneFile = false;
            if (legacyIndexScan.HasValue) connection.LegacyIndexScan = legacyIndexScan.Value;
            return new LiteDatabase(connection);
        }
    }
}
