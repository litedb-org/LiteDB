using System;
using Xunit;
using Xunit.Abstractions;

namespace LiteDB.Tests.Regressions
{
    // Harness-only (v6/harness-f-converted-wal): repeats the salt-dependent "format" cases and
    // the pinned-salt regression in process. Not part of any PR.
    public class ZzConvertedWalHarnessLoop_Tests
    {
        private readonly ITestOutputHelper _out;
        public ZzConvertedWalHarnessLoop_Tests(ITestOutputHelper output) => _out = output;

        [Fact]
        public void Loop()
        {
            var n = int.Parse(Environment.GetEnvironmentVariable("CW_LOOP") ?? "1");
            var failures = 0;
            for (var i = 0; i < n; i++)
            foreach (var password in new[] { null, "migration-power-loss" })
            foreach (var version in new byte[] { 8, 9 })
            {
                var tests = new ConvertedWalFormat_Tests();
                try { tests.Damaged_modern_wal_beside_legacy_data_refuses_twice_without_mutation(password, version, "format"); }
                catch (Exception ex) { failures++; _out.WriteLine($"iter {i} format({password},{version}) FAILED: {ex.Message}"); }
                try { tests.Cleared_format_marker_is_refused_whatever_salt_the_first_trailer_carries(password, version); }
                catch (Exception ex) { failures++; _out.WriteLine($"iter {i} pinned({password},{version}) FAILED: {ex.Message}"); }
            }
            _out.WriteLine($"CW_LOOP iterations={n} cases={n * 8} failures={failures}");
            Console.WriteLine($"CW_LOOP iterations={n} cases={n * 8} failures={failures}");
            Assert.Equal(0, failures);
        }
    }
}
