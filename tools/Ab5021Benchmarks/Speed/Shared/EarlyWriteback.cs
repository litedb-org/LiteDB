#if DEV
using System.Reflection;
using LiteDB;

namespace SpeedReport;

/// <summary>
/// Turns off the hint that makes Linux write the log out while it grows, for the diagnosis in the commit set only.
/// There is no public setting for it. Durability does not depend on the hint.
/// </summary>
internal static class EarlyWriteback
{
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

    public static void Disable(LiteDatabase db) => Hint(db, out var disabled).SetValue(disabled, true);

    /// <summary>The hint belongs to the log stream, which must stay the same one for the whole run.</summary>
    public static bool IsDisabled(LiteDatabase db) => (bool)Hint(db, out var target).GetValue(target)!;

    private static FieldInfo Hint(LiteDatabase db, out object hint)
    {
        var disk = Field(Field(Field(Field(db, "_engine"), "_host"), "Engine"), "_disk");
        hint = Field(((Lazy<Stream>)Field(disk, "_writer")).Value, "_writeback");
        return hint.GetType().GetField("_disabled", Any)!;
    }

    private static object Field(object target, string name) =>
        target.GetType().GetField(name, Any)?.GetValue(target) ?? throw new MissingFieldException(target.GetType().Name, name);
}
#endif
