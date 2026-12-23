#if DEBUG || TESTING
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Engine
{
    /// <summary>
    /// A new page at the end of the file first needs a buffer. When there is none, the header must not
    /// count the page already: a rollback would write that header to the log.
    /// </summary>
    public class NewPageFailure_Tests
    {
        private static LiteEngine Open(Stream data, Stream log) => new LiteEngine(new EngineSettings { DataStream = data, LogStream = log });

        private static HeaderPage Header(LiteEngine engine) =>
            (HeaderPage)typeof(LiteEngine).GetField("_header", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(engine);

        private static string Describe(HeaderPage header) =>
            $"last {header.LastPageID}, free {header.FreeEmptyPageList}, " +
            $"written last {header.Buffer.ReadUInt32(HeaderPage.P_LAST_PAGE_ID)}, free {header.Buffer.ReadUInt32(HeaderPage.P_FREE_EMPTY_PAGE_ID)}";

        // Type and next page of every page the log holds, by page ID, and the header after each step.
        private static List<string> Run(int allocated, bool fail)
        {
            var trace = new List<string>();
            using var data = new MemoryStream();
            using var log = new MemoryStream();
            using (var engine = Open(data, log))
            {
                engine.Pragma("CHECKPOINT", 0);
                engine.Insert("docs", Enumerable.Range(1, 50).Select(i => new BsonDocument { ["_id"] = i, ["p"] = new string('p', 400) }), BsonAutoId.Int32);
                trace.Add("before: " + Describe(Header(engine)));

                engine.BeginTrans().Should().BeTrue();
                var transaction = engine.GetMonitor().GetThreadTransaction();
                var snapshot = transaction.CreateSnapshot(LockMode.Write, "docs", false);
                for (var i = 0; i < allocated; i++) snapshot.NewPage<DataPage>();
                if (fail)
                {
                    var last = Header(engine).LastPageID;
                    var cache = snapshot.CollectionPage.Buffer.Cache;
                    cache.SimulateNewPageFail = () => throw new OutOfMemoryException("no buffer");
                    Action request = () => snapshot.NewPage<DataPage>();
                    request.Should().Throw<OutOfMemoryException>();
                    cache.SimulateNewPageFail = null;
                    Header(engine).LastPageID.Should().Be(last);
                }
                trace.Add($"allocated: last {Header(engine).LastPageID}, free {Header(engine).FreeEmptyPageList}");
                trace.Add("new: " + string.Join(",", transaction.Pages.NewPages));
                trace.Add("local: " + string.Join(",", snapshot.LocalPages.Select(x => x.PageID)));

                engine.Rollback().Should().BeTrue();
                trace.Add("rolled back: " + Describe(Header(engine)));

                // The next transaction takes the returned pages, then new ones.
                engine.Insert("more", Enumerable.Range(1, 80).Select(i => new BsonDocument { ["_id"] = i, ["p"] = new string('m', 900) }), BsonAutoId.Int32);
                trace.Add("reused: " + Describe(Header(engine)));
                for (var id = 0u; id <= Header(engine).LastPageID; id++) trace.Add(Page(engine, id));
            }

            using (var engine = Open(data, log))
            {
                trace.Add("reopened: " + Describe(Header(engine)));
                foreach (var (name, count) in new[] { ("docs", 50), ("more", 80) })
                {
                    using var rows = engine.Query(name, new Query());
                    var found = 0;
                    while (rows.Read()) found++;
                    found.Should().Be(count);
                }
            }
            return trace;
        }

        private static string Page(LiteEngine engine, uint id)
        {
            using var rows = engine.Query($"$dump({id})", new Query());
            rows.Read().Should().BeTrue();
            var page = rows.Current;
            return $"{id}: {page["pageType"]} next {page["nextPageID"]} items {page["itemsCount"]}";
        }

        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        [InlineData(3)]
        public void A_failed_buffer_request_leaves_the_header_and_the_rollback_as_without_it(int allocated)
        {
            var expected = Run(allocated, fail: false);
            Run(allocated, fail: true).Should().Equal(expected);
        }
    }
}
#endif
