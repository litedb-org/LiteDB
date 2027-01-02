using System.Linq;

namespace LiteDB;

/// <summary>
/// A vector of single-precision numbers. A stored vector can have at most 65,535 values.
/// Without values (null) it is a BSON null, as other values are.
/// </summary>
public class BsonVector(float[] values) : BsonValue(values)
{
    public float[] Values => AsVector;

    public BsonValue Clone()
    {
        return new BsonVector((float[])Values?.Clone());
    }

    public override string ToString()
    {
        if (Values == null) return base.ToString();

        return $"[{string.Join(", ", Values.Select(v => v.ToString("0.###")))}]";
    }
}
