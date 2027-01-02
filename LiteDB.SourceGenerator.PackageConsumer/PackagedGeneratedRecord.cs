using System.Collections.Generic;
using LiteDB;

namespace LiteDB.SourceGenerator.PackageConsumer;

[BsonSourceGenerated]
public sealed partial class PackagedGeneratedRecord
{
    public ulong Unsigned { get; set; }
    public WideUnsigned State { get; set; }
    public Dictionary<string, object?> Fields { get; set; } = new();
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;

    // The next line has an effect only for the other generator in validate-source-generator-package-consumer.sh.
    // adds public string? Title { get; set; }
}
