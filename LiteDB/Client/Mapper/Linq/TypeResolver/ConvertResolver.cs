using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Text;
using static LiteDB.Constants;

namespace LiteDB
{
    internal class ConvertResolver : ITypeResolver
    {
        public LinqExpressionBinding ResolveMethod(MethodInfo method)
        {
            switch (method.Name)
            {
                case "ToInt32": return c => c.Parse("INT32");
                case "ToInt64": return c => c.Parse("INT64");
                case "ToDouble": return c => c.Parse("DOUBLE");
                case "ToDecimal": return c => c.Parse("DECIMAL");

                case "ToDateTime": return c => c.Parse("DATE");
                case "FromBase64String": return c => c.Parse("BINARY");
                case "ToBoolean": return c => c.Parse("BOOL");
                case "ToString": return c => c.Call("STRING", c.Argument(0));
            }

            return null;
        }

        public LinqExpressionBinding ResolveMember(MemberInfo member) => null;
        public LinqExpressionBinding ResolveCtor(ConstructorInfo ctor) => null;
    }
}