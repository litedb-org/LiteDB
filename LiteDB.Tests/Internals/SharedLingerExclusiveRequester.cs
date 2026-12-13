#if NET8_0_OR_GREATER
using System;
using System.Threading.Tasks;
using FluentAssertions;

namespace LiteDB.Internals
{
    /// <summary>
    /// A second process that performs exclusive operations (harness mode one-file-exclusive): a
    /// Direct open, a legacy-family Shared open, a one-file Shared open, Rebuild. Each command has
    /// one reply; <see cref="Result"/> parses it.
    /// </summary>
    internal sealed class SharedLingerExclusiveRequester : IDisposable
    {
        private static readonly TimeSpan StallWindow = TimeSpan.FromSeconds(30);
        private readonly MvccProcess _process;

        internal SharedLingerExclusiveRequester(string filename)
        {
            _process = new MvccProcess("one-file-exclusive", filename, null);
            this.Line().GetAwaiter().GetResult().Should().Be("ready");
        }

        internal Task<string> Line() => _process.ReadLine(StallWindow);

        /// <summary>Send a command; the returned task completes with its reply.</summary>
        internal Task<string> Send(string command)
        {
            _process.Send(command);
            return this.Line();
        }

        internal Result Do(string command) => new Result(this.Send(command).GetAwaiter().GetResult());

        internal void Kill() => _process.Kill(sharedFilesRemainOpen: true).GetAwaiter().GetResult();

        internal void Exit()
        {
            _process.Send("exit");
            this.Line().GetAwaiter().GetResult().Should().Be("done");
            _process.Finish().GetAwaiter().GetResult();
        }

        public void Dispose() => _process.Dispose();

        /// <summary><c>command:ok:ms:outcome:increments:tail</c> or <c>command:refused:ms:outcome:increments:type:message</c>.</summary>
        internal sealed class Result
        {
            internal readonly string Line, Outcome, Type, Message;
            internal readonly bool Ok;
            internal readonly long Milliseconds, Increments, Tail;

            internal Result(string line)
            {
                Line = line;
                var parts = line.Split(':', 7);
                parts.Length.Should().BeGreaterThanOrEqualTo(6, "a result line: " + line);
                Ok = parts[1] == "ok";
                (Ok || parts[1] == "refused").Should().BeTrue("a result line: " + line);
                Milliseconds = long.Parse(parts[2]);
                Outcome = parts[3];
                Increments = long.Parse(parts[4]);
                if (Ok) Tail = long.Parse(parts[5]);
                else
                {
                    Type = parts[5];
                    Message = parts.Length > 6 ? parts[6] : "";
                }
            }

            public override string ToString() => Line;
        }
    }
}
#endif
