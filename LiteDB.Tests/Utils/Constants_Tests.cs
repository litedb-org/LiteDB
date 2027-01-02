using System;
using System.Globalization;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Utils
{
    public class Constants_Tests
    {
        [Fact]
        public void Ensure_Formats_Message()
        {
            var exception = Assert.Throws<LiteException>(() =>
                Constants.ENSURE(false, "value {0} / {1}", 7, "x"));

            exception.ErrorCode.Should().Be(LiteException.INVALID_DATAFILE_STATE);
            exception.Message.Should().Be("value 7 / x");
        }

        [Fact]
        public void Ensure_formats_the_same_message_for_every_number_of_arguments()
        {
            var previous = CultureInfo.CurrentCulture;
            var address = new PageAddress(12, 3);
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");
            try
            {
                Message(() => Constants.ENSURE(false, "at {0}", address)).Should().Be("at 0012:03");
                Message(() => Constants.ENSURE(false, "number {0}", 1.5d)).Should().Be("number 1.5");
                Message(() => Constants.ENSURE(false, "type {0}", BsonType.Int32)).Should().Be("type Int32");
                Message(() => Constants.ENSURE(false, "nothing {0}.", (string)null)).Should().Be("nothing .");
                Message(() => Constants.ENSURE(false, "{1} then {0}", address, new BsonValue(2.5d))).Should().Be("2.5 then 0012:03");
                Message(() => Constants.ENSURE(false, "{0} {1} {2}", 1, "2", 3L)).Should().Be("1 2 3");
                Message(() => Constants.ENSURE(false, "{0} {1}", new object[] { 1, 2 })).Should().Be("1 2");
                Message(() => Constants.ENSURE(true, false, "both")).Should().Be("both");
                Message(() => Constants.ENSURE(false, "plain {0}")).Should().Be("plain {0}");
            }
            finally
            {
                CultureInfo.CurrentCulture = previous;
            }

            Constants.ENSURE(true, "not formatted {0} {5}", address);
            Constants.ENSURE(true, "not formatted {0} {5}", address, 1);
        }

        private static string Message(Action check)
        {
            var exception = Assert.Throws<LiteException>(check);

            exception.ErrorCode.Should().Be(LiteException.INVALID_DATAFILE_STATE);
            return exception.Message;
        }
    }
}
