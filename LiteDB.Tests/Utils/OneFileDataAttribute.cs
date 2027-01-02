using System.Collections.Generic;
using System.Reflection;
using Xunit.Sdk;

namespace LiteDB.Tests.Utils;

/// <summary>InlineData of a case that needs one-file Shared: reported as skipped where that is not supported.</summary>
sealed class OneFileDataAttribute : DataAttribute
{
    private readonly object[] _data;

    public OneFileDataAttribute(params object[] data)
    {
        _data = data;
#if NET8_0_OR_GREATER
        if (!LiteDB.Client.Shared.SharedMemoryAuthority.IsPlatformQualified)
#endif
            Skip = "One-file Shared is not supported here.";
    }

    public override IEnumerable<object[]> GetData(MethodInfo testMethod) => new[] { _data };
}
