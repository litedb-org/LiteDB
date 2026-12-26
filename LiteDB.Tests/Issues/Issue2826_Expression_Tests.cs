using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Issues
{
    /// <summary>
    /// A hostile index expression must not run for minutes or fill the memory
    /// </summary>
    public class Issue2826_Expression_Tests
    {
        [Theory]
        [InlineData("COUNT($.a[@.b[@.c[@.d = 1] = 1] = 1])", false)]
        [InlineData("COUNT($.a[@.b = 1]) + COUNT($.a[@.b = 1]) + COUNT($.a[@.b = 1])", true)]
        [InlineData("$.a[0].b[*].c[1].d[2]", true)]
        [InlineData("[$.a,[$.b,[$.c,[$.d]]]]", false)]
        [InlineData("$.a[@.price > $.max].name", false)]
        [InlineData("$.a[$.a = $.a]", false)]
        [InlineData("$.a[@.price > 5].name", true)]
        [InlineData("$.a[*].$.a[*]", false)]
        [InlineData("COUNT($.a[*].($.a[*]))", false)]
        [InlineData("MAX($.a[*].COUNT($.a[*]))", false)]
        [InlineData("$.a[*].$id", true)]
        [InlineData("$.a[@.n = 4].$id", true)]
        [InlineData("$.a[COUNT($.a[*]) = @]", false)]
        [InlineData("$.a[@ = $.b + $.b]", false)]
        [InlineData("RPAD($.a, 1900000000, 'b')", false)]
        [InlineData("RPAD($.a, 10, 'b')", true)]
        [InlineData("LPAD(SUBSTRING($.a, 0, 5), 10, 'b')", true)]
        [InlineData("LPAD(SUBSTRING($.a, 0, 5), 10000, 'b')", false)]
        [InlineData("FORMAT($.a, 'D1000000')", false)]
        [InlineData("FORMAT($.a, 'D001000')", false)]
        [InlineData("FORMAT($.a, $.b)", false)]
        [InlineData("FORMAT($.a, 'yyyyMMdd')", true)]
        [InlineData("FORMAT($.a, '0000000000.00')", true)]
        [InlineData("FORMAT($.a, 'D' + '9999999')", false)]
        [InlineData("JOIN($.a[*], ',')", true)]
        [InlineData("JOIN($.a[*])", true)]
        [InlineData("JOIN($.a[*], $.b)", false)]
        [InlineData("LENGTH(JSON($.a))", false)]
        [InlineData("$.a + (1 LIKE $.b)", false)]
        [InlineData("COUNT($.a[*] ALL IN $.a)", false)]
        [InlineData("$.like", true)]
        [InlineData("$.a[*].in", true)]
        [InlineData("ALL($.a[*])", true)]
        [InlineData("ITEMS($.a)", true)]
        [InlineData("COUNT(ITEMS($.a))", true)]
        [InlineData("JOIN(ITEMS($.a), 'x')", false)]
        [InlineData("ARRAY(ITEMS($.a))", false)]
        [InlineData("JOIN($.a[*], ',') + JOIN($.b[*], ',')", true)]
        [InlineData("JOIN($.a[*], 'xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx') + JOIN($.b[*], 'xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx')", false)]
        [InlineData("$.a[FORMAT(@, 'D600') + FORMAT(@, 'D600') = 'a']", false)]
        [InlineData("FORMAT($.a, 'D9') + LPAD($.b, 20, '0')", true)]
        [InlineData("LPAD($.a, 600, '0') + RPAD($.b, 600, '0')", false)]
        [InlineData("$.a + $.a + $.a + $.a + $.a + $.a + $.a + $.a + $.a + $.a + $.a", false)]
        [InlineData("$.a + $.b + $.c + $.d + $.e + $.f + $.g + $.h + $.i + $.j", true)]
        [InlineData("a + a + a + a + a + a + a + a + a + a + a", false)]
        [InlineData("{ a: $.a, b: true, c: null }", true)]
        [InlineData("LENGTH(ITEMS($.a))", false)]
        [InlineData("[ITEMS($.a)]", false)]
        [InlineData("{ a: ITEMS($.a) }", false)]
        [InlineData("MAX(ITEMS($.items))", true)]
        [InlineData("ITEMS($.array)", true)]
        [InlineData("$.a[COUNT(*.b[*]) > 1]", false)]
        [InlineData("FIRST(*.a)", false)]
        [InlineData("$.a * 2", true)]
        [InlineData("($.a + 1) * $.b", true)]
        [InlineData("[*]", false)]
        [InlineData("COUNT(*)", false)]
        [InlineData("STRING([STRING([STRING([STRING([$.a])])])])", false)]
        [InlineData("STRING(ARRAY(STRING({ a: STRING([STRING(EXTEND($.a, $.b))]) })))", false)]
        [InlineData("[[1, 2], [3, $.a]]", true)]
        [InlineData("FORMAT($.a, 'D1} {0:D9999')", false)]
        [InlineData("$.a[@.b[*] ALL = 1]", false)]
        [InlineData("$.a[@.b = 1 && @.c > 2]", true)]
        [InlineData("$.a[*].first-name", true)]
        [InlineData("$.a[0].first-name.last-name", true)]
        [InlineData("$.a[-1].b[-1].c[-1]", true)]
        [InlineData("[$.a = 1 && [$.b = 1 && [$.c = 1 && [$.d]] = 1] = 1]", false)]
        public void Expressions_that_can_take_too_long_are_refused(string expression, bool isAllowed)
        {
            string reason;

            // the operators of v5 are found while the expression is translated
            try
            {
                reason = ExpressionGuardV7.FindReasonAgainst(ExpressionV7.Translate(expression));
            }
            catch (LiteException ex)
            {
                reason = ex.Message;
            }

            (reason == null).Should().Be(isAllowed, reason ?? "");
        }
    }
}
