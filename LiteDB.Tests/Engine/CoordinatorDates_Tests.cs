#if !NETFRAMEWORK
#pragma warning disable LITEDB_EXPERIMENTAL_COORDINATOR
using System;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Client.Coordinated;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Engine
{
    /// <summary>A client that sends its command to the coordinator must get what a local engine gives.</summary>
    [Collection(LocalZoneCollection.Collection)]
    public class CoordinatorDates_Tests
    {
        [Theory]
        [InlineData("Europe/Moscow", false)]
        [InlineData("Europe/Moscow", true)]
        [InlineData("Europe/Vienna", false)]
        [InlineData("Europe/Vienna", true)]
        [InlineData("UTC", false)]
        public void A_client_keeps_every_date_and_its_kind(string zone, bool utcDate)
        {
            using var local = new LocalZone(zone);
            using var file = new TempFile();
            using var host = new CoordinatedEngine(file.Filename);
            using var client = new CoordinatedEngine(file.Filename);
            client.IsCoordinator.Should().BeFalse();
            using var db = new LiteDatabase(client, disposeOnClose: false) { UtcDate = utcDate };
            // Moscow repeats an hour that .NET cannot tell apart
            var instants = Enumerable.Range(0, 8).Select(i => new DateTime(2014, 10, 25, 20, 0, 0, DateTimeKind.Utc).AddMinutes(30 * i)).ToArray();
            var rows = db.GetCollection("rows");
            rows.EnsureIndex("hour", "HOUR($.t)");
            rows.Insert(instants.Select((x, i) => new BsonDocument { ["_id"] = x, ["n"] = i, ["t"] = x, ["end"] = DateTime.MaxValue }));

            // in a transaction every read goes through the coordinator
            db.BeginTrans().Should().BeTrue();
            var all = rows.FindAll().ToList();
            all.SelectPlain(x => x["t"].AsDateTime.Kind).Distinct().Should().Equal(utcDate ? DateTimeKind.Utc : DateTimeKind.Local);
            all.Select(x => x["_id"]).Should().Equal(instants.Select(x => new BsonValue(x)));
            all.Select(x => x["end"].AsDateTime).Distinct().Should().Equal(DateTime.MaxValue);
            foreach (var row in all)
            {
                row["n"] = row["n"].AsInt32 + 100;
                rows.Update(row).Should().BeTrue();
            }
            var mixed = db.Execute("SELECT { u: TO_UTC($.t), l: TO_LOCAL($.t) } FROM rows").ToList();
            mixed.Select(x => x["u"].AsDateTime).Should().Equal(instants).And.OnlyContain(x => x.Kind == DateTimeKind.Utc);
            mixed.SelectPlain(x => x["l"].AsDateTime.Kind).Distinct().Should().Equal(DateTimeKind.Local);
            db.Execute("SELECT { h: HOUR(@0) } FROM rows LIMIT 1", instants[0]).Single()["h"].AsInt32.Should().Be(instants[0].Hour, "the argument is UTC");
            db.Commit().Should().BeTrue();

            for (var i = 0; i < instants.Length; i++)
            {
                rows.DeleteMany("$.t = @0", new BsonValue(instants[i])).Should().Be(1);
                rows.FindAll().Select(x => x["n"].AsInt32).Should().Equal(Enumerable.Range(i + 101, instants.Length - i - 1));
            }
        }

        [Theory]
        [InlineData("Europe/Vienna")]
        [InlineData("America/New_York")]
        public void A_message_keeps_kinds_in_any_order_and_without_a_change_for_local_dates(string zone)
        {
            using var local = new LocalZone(zone);
            var utc = new DateTime(2020, 10, 25, 0, 30, 0, DateTimeKind.Utc);
            var late = new DateTime(9999, 12, 31, 23, 30, 0, DateTimeKind.Utc);
            BsonDocument Send(BsonDocument message)
            {
                using var stream = new MemoryStream();
                CoordinatorProtocol.Write(stream, message);
                stream.Position = 0;
                return CoordinatorProtocol.Read(stream);
            }

            var received = Send(new BsonDocument
            {
                ["a"] = utc,
                ["row"] = new BsonDocument { ["x"] = utc.ToLocalTime(), ["_id"] = utc, ["list"] = new BsonArray { late, DateTime.MaxValue, new DateTime(DateTime.MinValue.Ticks, DateTimeKind.Utc), utc.ToLocalTime(), new DateTime(DateTime.MaxValue.Ticks, DateTimeKind.Utc) } },
                ["z"] = utc
            });

            received.Keys.Should().Equal("a", "row", "z");
            foreach (var value in new[] { received["a"], received["z"], received["row"]["_id"] }) value.AsDateTime.Should().Be(utc).And.BeIn(DateTimeKind.Utc);
            received["row"]["x"].AsDateTime.Should().Be(utc.ToLocalTime()).And.BeIn(DateTimeKind.Local);
            var list = received["row"]["list"].AsArray;
            list[0].AsDateTime.Should().Be(late).And.BeIn(DateTimeKind.Utc);
            list[1].AsDateTime.Should().Be(DateTime.MaxValue);
            list[2].AsDateTime.Should().Be(DateTime.MinValue);
            list[4].AsDateTime.Should().Be(DateTime.MaxValue);
            list[3].Should().Be(new BsonValue(utc));
            list[3].AsDateTime.Kind.Should().Be(DateTimeKind.Local);

            Send(new BsonDocument { ["a"] = utc.ToLocalTime() })["a"].AsDateTime.Kind.Should().Be(DateTimeKind.Local);
        }

        /// <summary>Older versions stored documents of any depth, and a thread can have little stack left.</summary>
        [Theory]
        [InlineData(3, true)]
        [InlineData(20000, false)]
        public void Dates_in_deep_documents_keep_their_instant_and_kind(int depth, bool lowStack)
        {
            using var local = new LocalZone("Europe/Vienna");
            var utc = new DateTime(2020, 10, 25, 0, 30, 0, DateTimeKind.Utc);
            var stored = BsonValue.FromStoredDate(utc);
            var message = new BsonDocument { ["t"] = utc, ["l"] = stored };
            for (var i = 1; i < depth; i++) message = new BsonDocument { ["t"] = utc, ["n"] = new BsonArray { message }, ["l"] = stored };

            void AssertDates(BsonDocument document, DateTimeKind kind)
            {
                for (var i = 0; i < depth; i++)
                {
                    if (document["t"].UtcInstant != utc || document["t"].AsDateTime.Kind != kind) Assert.Fail("t changed at " + i);
                    if (document["l"].UtcInstant != utc || document["l"].AsDateTime.Kind != DateTimeKind.Local) Assert.Fail("l changed at " + i);
                    if (i < depth - 1) document = document["n"][0].AsDocument;
                }
            }

            void Test()
            {
                using var stream = new MemoryStream();
                CoordinatorProtocol.Write(stream, message);
                stream.Position = 0;
                AssertDates(CoordinatorProtocol.Read(stream), DateTimeKind.Utc);
                AssertDates(message.WithStoredDates().AsDocument, DateTimeKind.Local);
            }

            if (lowStack) NestedDocuments.RunWithLowStack(Test);
            else NestedDocuments.RunWithStack(1024, Test);
        }

        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        public void A_message_with_fewer_kinds_than_dates_ends_the_session_only(int count)
        {
            var date = new DateTime(2020, 7, 1, 0, 0, 0, DateTimeKind.Utc);
            var body = BsonSerializer.Serialize(new BsonDocument { ["op"] = "hello", ["t"] = new BsonArray { date, date }, ["utc"] = new byte[count] });
            using var stream = new MemoryStream();
            stream.Write(BitConverter.GetBytes(body.Length), 0, 4);
            stream.Write(body, 0, body.Length);
            stream.Position = 0;

            // the host closes the session on this type; any other would end its process
            Assert.Throws<IOException>(() => CoordinatorProtocol.Read(stream));
        }

        [Fact]
        public void A_message_that_only_the_kinds_make_too_large_is_refused_before_it_is_sent()
        {
            var limit = CoordinatorProtocol.MaxMessageBytes;
            var dates = new BsonDocument { ["t"] = new BsonArray(Enumerable.Range(0, 100).Select(i => new BsonValue(new DateTime(2020, 7, 1, 0, 0, 0, i == 0 ? DateTimeKind.Local : DateTimeKind.Utc)))) };
            try
            {
                CoordinatorProtocol.MaxMessageBytes = dates.GetBytesCount(true) + 50;
                using var stream = new MemoryStream();
                Assert.Throws<LiteException>(() => CoordinatorProtocol.Write(stream, dates));
                stream.Length.Should().Be(0);
                CoordinatorProtocol.MaxMessageBytes += 100;
                CoordinatorProtocol.Write(stream, dates);
                stream.Position = 0;
                CoordinatorProtocol.Read(stream)["t"][1].AsDateTime.Kind.Should().Be(DateTimeKind.Utc);
            }
            finally
            {
                CoordinatorProtocol.MaxMessageBytes = limit;
            }
        }
    }
}
#endif
