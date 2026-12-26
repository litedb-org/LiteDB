using System.Linq;

namespace LiteDB;

/// <summary>
/// A vector of single-precision numbers. A stored vector can have at most 65,535 values.
/// </summary>
public class BsonVector(float[] values) : BsonValue(values)
{
    public float[] Values => AsVector;

    public BsonValue Clone()
    {
        return new BsonVector((float[])Values.Clone());
    }

    public override string ToString()
    {
        return $"[{string.Join(", ", Values.Select(v => v.ToString("0.###")))}]";
    }
}
