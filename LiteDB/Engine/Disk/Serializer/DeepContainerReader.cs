using System.Collections.Generic;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    /// <summary>
    /// Reads or skips a container without recursion, below the nesting limit or where the stack is low. LiteDB up to
    /// 5.0.21 stored documents of any depth, so only the size of a stored document bounds the depth here.
    /// </summary>
    internal static class DeepContainerReader
    {
        private readonly struct Level
        {
            public Level(BsonValue container, long end)
            {
                this.Container = container;
                this.End = end;
            }

            /// <summary>The document or array being filled, null while skipping.</summary>
            public BsonValue Container { get; }

            public long End { get; }
        }

        public static void ReadInto(BufferReader reader, BsonValue container, bool utcDate, int depth) => Run(reader, container, utcDate, depth);

        public static void Skip(BufferReader reader, int depth) => Run(reader, null, false, depth);

        private static void Run(BufferReader reader, BsonValue root, bool utcDate, int depth)
        {
            var parents = new Stack<Level>();
            var current = new Level(root, ReadEnd(reader));

            while (true)
            {
                if (reader.Position < current.End)
                {
                    var type = reader.ReadByte();
                    string name = null;

                    if (current.Container == null) BsonElementReader.SkipCString(reader);
                    else name = reader.ReadCString();

                    if (type == 0x03 || type == 0x04)
                    {
                        BsonValue child = null;

                        if (current.Container != null)
                        {
                            child = type == 0x03 ? (BsonValue)new BsonDocument() : new BsonArray();
                            Add(current.Container, name, child);
                        }

                        var end = ReadEnd(reader);
                        ENSURE(end < current.End, "BSON container exceeds its parent container boundary");

                        parents.Push(current);
                        reader.EnsureNesting(depth + parents.Count);
                        current = new Level(child, end);
                    }
                    else if (current.Container == null)
                    {
                        ENSURE(type != 0, "unexpected terminator inside BSON container");
                        BsonElementReader.SkipValue(reader, type, 0, current.End);
                    }
                    else
                    {
                        Add(current.Container, name, BsonElementReader.ReadScalar(reader, type, utcDate, current.End));
                    }
                }
                else
                {
                    ENSURE(reader.Position == current.End, "BSON element exceeds its declared container boundary");
                    ENSURE(reader.ReadByte() == 0, "BSON container must end with a null terminator");

                    if (parents.Count == 0) return;

                    current = parents.Pop();
                }
            }
        }

        private static long ReadEnd(BufferReader reader)
        {
            var length = reader.ReadInt32();
            ENSURE(length >= 5 && length <= MAX_DOCUMENT_SIZE,
                "BSON container length must include its header and terminator and stay within the document limit");
            var end = (long)reader.Position + length - 5;
            ENSURE(end <= int.MaxValue, "BSON container length exceeds the supported buffer range");
            return end;
        }

        private static void Add(BsonValue container, string name, BsonValue value)
        {
            if (container.IsArray) container.AsArray.Add(value);
            else container.AsDocument[name] = value;
        }
    }
}
