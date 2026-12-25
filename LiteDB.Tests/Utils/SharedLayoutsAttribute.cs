using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Xunit.Sdk;

namespace LiteDB.Tests
{
    /// <summary>
    /// A theory row for each layout of Shared storage: its last argument is whether that is one file, which .NET
    /// Framework and some platforms refuse.
    /// </summary>
    [AttributeUsage(AttributeTargets.Method, AllowMultiple = true)]
    public sealed class SharedLayoutsAttribute : DataAttribute
    {
        private readonly object[] _arguments;

        public SharedLayoutsAttribute(params object[] arguments) => _arguments = arguments;

        /// <summary>For what only one file does; without a row where that is refused.</summary>
        public bool OneFileOnly { get; set; }

        public override IEnumerable<object[]> GetData(MethodInfo testMethod)
        {
            if (!this.OneFileOnly) yield return _arguments.Concat(new object[] { false }).ToArray();
#if NET8_0_OR_GREATER
            if (OneFileTestPlatform.Reason == null) yield return _arguments.Concat(new object[] { true }).ToArray();
#endif
        }
    }
}
