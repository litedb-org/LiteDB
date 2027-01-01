using System;
using System.Collections.Generic;
using System.Text;

namespace LiteDB.Engine
{
    /// <summary>
    /// v3 and v4 tell field names apart that differ only in case, and this version does not. Finds the documents that lose a
    /// field this way. The bytes must be those of a document that could be read.
    /// </summary>
    internal static class FieldNamesV7
    {
        private const byte TYPE_DOCUMENT = 3;
        private const byte TYPE_ARRAY = 4;
        private const byte TYPE_VECTOR = 100;

        /// <summary>
        /// Get the name of a field that the document lost, because another one has the same name in this version, or null
        /// </summary>
        /// <param name="bytes">Stored bytes</param>
        /// <param name="document">The same document as this version reads it</param>
        /// <param name="id">The value of the field `_id` in exactly this spelling, if a field was lost</param>
        public static string FindLost(byte[] bytes, BsonDocument document, out BsonValue id)
        {
            id = null;

            if (Count(bytes) == Count(document)) return null;

            id = GetId(bytes);

            return FindRepeated(bytes);
        }

        /// <summary>
        /// Count the values in a document. v4 has no nesting limit, so this and all methods below do not call themselves.
        /// </summary>
        private static int Count(BsonDocument document)
        {
            var walk = new ContainerWalk(document);
            var count = 0;

            do
            {
                while (walk.Next(out _, out var value))
                {
                    count++;

                    if (value.IsDocument || value.IsArray) walk.Enter(value);
                }
            }
            while (walk.Leave());

            return count;
        }

        private static int Count(byte[] bytes)
        {
            var position = 4;
            var count = 0;

            for (var depth = 1; depth > 0;)
            {
                var type = bytes[position++];

                if (type == 0)
                {
                    depth--;
                    continue;
                }

                count++;

                while (bytes[position++] != 0) { }

                if (IsContainer(type))
                {
                    position += 4;
                    depth++;
                }
                else
                {
                    Skip(bytes, type, ref position);
                }
            }

            return count;
        }

        /// <summary>
        /// Get the first name that a document has twice
        /// </summary>
        private static string FindRepeated(byte[] bytes)
        {
            var position = 4;
            var parents = new Stack<HashSet<string>>();

            // null for an array
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            while (true)
            {
                var type = bytes[position++];

                if (type == 0)
                {
                    if (parents.Count == 0) return null;

                    names = parents.Pop();
                    continue;
                }

                var name = ReadName(bytes, ref position);

                if (names != null && names.Add(name) == false) return name;

                if (IsContainer(type))
                {
                    position += 4;
                    parents.Push(names);
                    names = type == TYPE_ARRAY ? null : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                }
                else
                {
                    Skip(bytes, type, ref position);
                }
            }
        }

        private static bool IsContainer(byte type) => type == TYPE_DOCUMENT || type == TYPE_ARRAY;

        private static BsonValue GetId(byte[] bytes)
        {
            var position = 4;

            while (bytes[position] != 0)
            {
                var start = position;
                var type = bytes[position++];
                var name = ReadName(bytes, ref position);

                if (IsContainer(type)) position += BitConverter.ToInt32(bytes, position);
                else Skip(bytes, type, ref position);

                if (name != "_id") continue;

                // a document with this field only
                var document = new byte[4 + position - start + 1];

                BitConverter.GetBytes(document.Length).CopyTo(document, 0);
                Buffer.BlockCopy(bytes, start, document, 4, position - start);

                return BsonSerializer.Deserialize(document, utcDate: true)["_id"];
            }

            return null;
        }

        private static string ReadName(byte[] bytes, ref int position)
        {
            var start = position;

            while (bytes[position] != 0) position++;

            return Encoding.UTF8.GetString(bytes, start, position++ - start);
        }

        private static void Skip(byte[] bytes, byte type, ref int position)
        {
            switch (type)
            {
                case 0x01:
                case 0x09:
                case 0x12: position += 8; break;
                case 0x02: position += 4 + BitConverter.ToInt32(bytes, position); break;
                case 0x05: position += 5 + BitConverter.ToInt32(bytes, position); break;
                case 0x07: position += 12; break;
                case 0x08: position += 1; break;
                case 0x10: position += 4; break;
                case 0x13: position += 16; break;
                case 0x0A:
                case 0x7F:
                case 0xFF: break;
                case TYPE_VECTOR: throw PageV7.Damaged("it has a value of a type that v4 does not have");
                default: throw PageV7.Damaged($"it has a value of the unknown type {type}");
            }
        }
    }
}
