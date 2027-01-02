using System.Runtime.InteropServices;
using Xunit;

namespace LiteDB.Tests.Utils;

/// <summary>A theory about Windows-only behaviour: reported as skipped elsewhere, not as passed.</summary>
sealed class WindowsTheoryAttribute : TheoryAttribute
{
    public WindowsTheoryAttribute()
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) Skip = "Windows only.";
    }
}
