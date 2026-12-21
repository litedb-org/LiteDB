using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;

using FluentAssertions;
using Xunit;

namespace LiteDB.Tests.Database
{
    /// <summary>
    /// A single option without a ';' is parsed as options only when its key is a known option
    /// name; anything else is a filename. A key missing from that list is silently ignored in
    /// the bare form (it becomes a filename and the setting keeps its default).
    /// </summary>
    public class ConnectionStringBareKey_Tests
    {
        // Every option key the parser reads, with a non-default value and the setting it must produce.
        // A key added to the parser needs a row here; the property check below enforces it.
        public static IEnumerable<object[]> Keys => Rows.Select(row => new object[] { row.Key, row.Value, row.Expected });

        private static readonly (string Key, string Property, string Value, string Expected)[] Rows =
        {
            ("connection", nameof(ConnectionString.Connection), "shared", "Shared"),
            ("filename", nameof(ConnectionString.Filename), "bare.db", "bare.db"),
            ("password", nameof(ConnectionString.Password), "secret", "secret"),
            ("initial size", nameof(ConnectionString.InitialSize), "1MB", "1048576"),
            ("initialsize", nameof(ConnectionString.InitialSize), "1MB", "1048576"),
            ("index migration limit size", nameof(ConnectionString.IndexMigrationLimitSize), "2MB", "2097152"),
            ("legacy index scan", nameof(ConnectionString.LegacyIndexScan), "true", "True"),
            ("cache size", nameof(ConnectionString.CacheSize), "64MB", "67108864"),
            ("transaction pages", nameof(ConnectionString.TransactionPageLimit), "32", "32"),
            ("memory profile", nameof(ConnectionString.MemoryProfile), "LowMemory", "LowMemory"),
            ("compact storage", nameof(ConnectionString.CompactStorage), "Legacy", "Legacy"),
            ("readonly", nameof(ConnectionString.ReadOnly), "true", "True"),
            ("upgrade", nameof(ConnectionString.Upgrade), "true", "True"),
            ("auto-rebuild", nameof(ConnectionString.AutoRebuild), "true", "True"),
            ("reject invalid local time", nameof(ConnectionString.RejectInvalidLocalTime), "true", "True"),
            ("collation", nameof(ConnectionString.Collation), "en-US/IgnoreCase", "en-US/IgnoreCase"),
            ("durable commits", nameof(ConnectionString.DurableCommits), "false", "False"),
            ("shared one file", nameof(ConnectionString.SharedOneFile), "false", "False"),
            ("shared memory size", nameof(ConnectionString.SharedMemorySize), "2MB", "2097152"),
            ("shared process capacity", nameof(ConnectionString.SharedProcessCapacity), "8", "8"),
            ("shared generation capacity", nameof(ConnectionString.SharedGenerationCapacity), "16", "16"),
            ("shared linger", nameof(ConnectionString.SharedLinger), "250", "250"),
            ("checkpoint syncs experimental", nameof(ConnectionString.CheckpointSyncsExperimental), "true", "True"),
            ("admission", nameof(ConnectionString.Admission), "unsafe-shared-storage", "UnsafeSharedStorage"),
        };

        [Theory]
        [MemberData(nameof(Keys))]
        public void Bare_Key_Value_Is_Parsed_As_An_Option(string key, string value, string expected)
        {
            var defaults = new ConnectionString();
            Read(defaults, key).Should().NotBe(expected, "the value must differ from the default to prove it was applied");

            var bare = new ConnectionString(key + "=" + value);

            if (key != "filename") bare.Filename.Should().BeEmpty($"`{key}={value}` is an option, not a filename");
            Read(bare, key).Should().Be(expected, $"the bare `{key}={value}` must apply the setting");
            Read(new ConnectionString(key + "=" + value + ";"), key).Should().Be(expected, "the separated form agrees");
            Read(new ConnectionString(key.ToUpperInvariant() + " = " + value), key).Should().Be(expected, "keys are case-insensitive");
        }

        // Settings whose bare form has its own test below.
        private static readonly string[] CoveredBelow = { nameof(ConnectionString.CheckpointSyncs) };

        [Fact]
        public void Bare_Checkpoint_Syncs_Is_An_Option_And_Experimental_Modes_Need_The_Opt_In()
        {
            // Mode 4 needs no opt-in: the bare form applies it and names no file.
            var four = new ConnectionString("checkpoint syncs=4");
            four.Filename.Should().BeEmpty("`checkpoint syncs=4` is an option, not a filename");
            four.CheckpointSyncs.Should().Be(4);

            // A bare experimental mode is read as the option, so it is refused, naming the opt-in key (D-03).
            foreach (var bare in new[] { "checkpoint syncs=2", "Checkpoint Syncs = 1" })
            {
                Action parse = () => new ConnectionString(bare);
                parse.Should().Throw<ArgumentException>().WithMessage("*Checkpoint Syncs Experimental=true*");
            }

            var two = new ConnectionString("checkpoint syncs=2;checkpoint syncs experimental=true");
            two.CheckpointSyncs.Should().Be(2);
            two.Filename.Should().BeEmpty();
        }

        [Fact]
        public void Every_Public_Setting_Has_A_Bare_Key_Row()
        {
            var settings = typeof(ConnectionString).GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Where(property => property.CanWrite && property.GetIndexParameters().Length == 0)
                .Select(property => property.Name);

            settings.Should().BeSubsetOf(Rows.Select(row => row.Property).Concat(CoveredBelow),
                "every connection-string setting needs a bare key=value row, so a key missing from the option-name list fails here");
        }

        [Fact]
        public void Reserved_Shared_Linger_Checkpoint_Is_An_Option_Name_With_No_Effect()
        {
            // docs/shared-one-file-linger.md reserves the key and no build reads it. The bare form must
            // still name an option, so a later build that reads it cannot change what the string means.
            var reserved = new ConnectionString("shared linger checkpoint=true");

            reserved.Filename.Should().BeEmpty();
            reserved["shared linger checkpoint"].Should().Be("true");
            reserved.ToString().Should().Be(new ConnectionString().ToString(), "the key changes no setting");
        }

        [Fact]
        public void Unknown_Single_Key_Stays_A_Filename()
        {
            // Positive control: the option-name list does not turn every `a=b` into options.
            new ConnectionString("not an option=1").Filename.Should().Be("not an option=1");
        }

        private static string Read(ConnectionString connection, string key)
        {
            object value = key switch
            {
                "connection" => connection.Connection,
                "filename" => connection.Filename,
                "password" => connection.Password,
                "initial size" or "initialsize" => connection.InitialSize,
                "index migration limit size" => connection.IndexMigrationLimitSize,
                "legacy index scan" => connection.LegacyIndexScan,
                "cache size" => connection.CacheSize,
                "transaction pages" => connection.TransactionPageLimit,
                "memory profile" => connection.MemoryProfile,
                "compact storage" => connection.CompactStorage,
                "readonly" => connection.ReadOnly,
                "upgrade" => connection.Upgrade,
                "auto-rebuild" => connection.AutoRebuild,
                "reject invalid local time" => connection.RejectInvalidLocalTime,
                "collation" => connection.Collation,
                "durable commits" => connection.DurableCommits,
                // The effective default depends on the platform; the override is what the string set.
                "shared one file" => connection.SharedOneFileOverride,
                "shared memory size" => connection.SharedMemorySize,
                "shared process capacity" => connection.SharedProcessCapacity,
                "shared generation capacity" => connection.SharedGenerationCapacity,
                "shared linger" => connection.SharedLinger,
                "checkpoint syncs experimental" => connection.CheckpointSyncsExperimental,
                "admission" => connection.Admission,
                _ => throw new ArgumentOutOfRangeException(nameof(key), key, "add the key to Read"),
            };
            return Convert.ToString(value, CultureInfo.InvariantCulture);
        }
    }
}
