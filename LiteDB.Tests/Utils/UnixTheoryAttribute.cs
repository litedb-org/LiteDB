using System.Runtime.InteropServices;
using Xunit;

namespace LiteDB.Tests.Utils;

/// <summary>A theory about Unix-only behaviour: reported as skipped on Windows, not as passed.</summary>
sealed class UnixTheoryAttribute : TheoryAttribute
{
    public UnixTheoryAttribute()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) Skip = "Unix only.";
    }
}
