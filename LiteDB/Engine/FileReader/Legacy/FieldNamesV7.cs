using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace LiteDB.Engine
{
    /// <summary>
    /// v3 and v4 tell field names apart that differ only in case, and this version does not. Finds the documents that lose a
    /// field this way. The bytes must be those of a document that could be read.
    /// </summary>
    internal static class FieldNamesV7
    {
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

            var position = 0;

            if (Count(bytes, ref position) == Count(document)) return null;

            position = 0;

            var names = new List<string>();

            FindRepeated(bytes, ref position, false, names);

            id = GetId(bytes);

            return names.FirstOrDefault();
        }

        private static int Count(BsonValue value)
        {
            if (value.IsDocument) return value.AsDocument.Values.Sum(x => 1 + Count(x));
            if (value.IsArray) return value.AsArray.Sum(x => 1 + Count(x));

            return 0;
        }

        private static int Count(byte[] bytes, ref int position)
        {
            var count = 0;

            position += 4;

            while (bytes[position] != 0)
            {
                var type = bytes[position++];

                count++;

                while (bytes[position++] != 0) { }

                if (type == 3 || type == 4) count += Count(bytes, ref position);
                else Skip(bytes, type, ref position);
            }

            position++;

            return count;
        }

        private static void FindRepeated(byte[] bytes, ref int position, bool isArray, List<string> result)
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            position += 4;

            while (bytes[position] != 0)
            {
                var type = bytes[position++];
                var name = ReadName(bytes, ref position);

                if (isArray == false && names.Add(name) == false) result.Add(name);

                if (type == 3 || type == 4) FindRepeated(bytes, ref position, type == 4, result);
                else Skip(bytes, type, ref position);
            }

            position++;
        }

        private static BsonValue GetId(byte[] bytes)
        {
            var position = 4;

            while (bytes[position] != 0)
            {
                var start = position;
                var type = bytes[position++];
                var name = ReadName(bytes, ref position);

                if (type == 3 || type == 4) position += BitConverter.ToInt32(bytes, position);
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
