#if !NETFRAMEWORK
using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Tests.Utils;
using Xunit;

namespace LiteDB.Internals
{
    /// <summary>
    /// The fstat fields that database admission reads (device, inode, links, mode, status-change time) must be
    /// the file's, on every ABI: x86-64, arm64, 32-bit ARM (struct stat64 with the inode at 96) and Darwin. The
    /// stat command (coreutils, busybox or BSD) reads them through its own C library. A wrong offset reads
    /// another field, which still looks like an identity: only an outside reference catches it.
    /// </summary>
    public class NativeStatLayout_Tests : IDisposable
    {
        private readonly string _file = Path.Combine(Path.GetTempPath(), "litedb-stat-" + Guid.NewGuid().ToString("N") + ".db");

        public NativeStatLayout_Tests() => File.WriteAllText(_file, "stat");

        public void Dispose()
        {
            try { File.Delete(_file); } catch (IOException) { }
        }

        [UnixFact]
        public void Native_stat_fields_match_the_stat_command()
        {
            var linux = RuntimeInformation.IsOSPlatform(OSPlatform.Linux);
            // Linux: %f is the raw mode in hex; BSD: %p is the mode in octal. Both print the device in decimal.
            var fields = Stat(linux ? "-c" : "-f", linux ? "%d %i %h %f %Z" : "%d %i %l %p %c").Split(' ');
            var device = ulong.Parse(fields[0], CultureInfo.InvariantCulture);
            var inode = ulong.Parse(fields[1], CultureInfo.InvariantCulture);
            var links = ulong.Parse(fields[2], CultureInfo.InvariantCulture);
            var mode = linux ? Convert.ToInt32(fields[3], 16) : Convert.ToInt32(fields[3], 8);
            var changed = long.Parse(fields[4], CultureInfo.InvariantCulture);

            using var stream = new FileStream(_file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var handle = stream.SafeFileHandle;
            DatabaseFileIdentity.Read(handle).Should().Be(device.ToString("X16") + "-" + inode.ToString("X16"));
            AdmissionDirectory.Links(handle).Should().Be(links);
            AdmissionDirectory.Mode(handle).Should().Be(mode);
            var change = DatabaseFileIdentity.ChangeTime(handle).Split('.');
            Convert.ToInt64(change[0], 16).Should().Be(changed);
            Convert.ToInt64(change[1], 16).Should().BeInRange(0, 999_999_999);
        }

        private string Stat(string option, string format)
        {
            var start = new ProcessStartInfo("stat") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            start.ArgumentList.Add(option);
            start.ArgumentList.Add(format);
            start.ArgumentList.Add(_file);
            using var process = Process.Start(start);
            var output = process.StandardOutput.ReadToEnd().Trim();
            process.WaitForExit();
            process.ExitCode.Should().Be(0, process.StandardError.ReadToEnd());
            return output;
        }
    }
}
#endif
