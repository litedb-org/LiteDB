using System;
using System.Collections.Generic;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    internal partial class BufferReader
    {
        /// <summary>Containers between two looks at the free stack, which costs more than reading a small container.</summary>
        private const int STACK_CHECK_INTERVAL = 16;

        /// <summary>
        /// Read a BsonDocument from reader
        /// </summary>
        public Result<BsonDocument> ReadDocument(HashSet<string> fields = null, int containerDepth = 1, int? storedLength = null)
        {
            var doc = new BsonDocument();

            try
            {
                if (this.IsDeeperNesting(containerDepth))
                {
                    DeepContainerReader.ReadInto(this, doc, _utcDate, containerDepth);
                    return doc;
                }

                var length = storedLength ?? this.ReadInt32();
                if (length == 0 && AllowZeroLengthDocument && containerDepth == 1) return doc;
                ENSURE(length >= 5 && length <= MAX_DOCUMENT_SIZE,
                    "document length must include its header and terminator and stay within the document limit");
                var end = (long)_position + length - 5;
                ENSURE(end <= int.MaxValue, "document length exceeds the supported buffer range");
                var remaining = fields == null || fields.Count == 0 ? null : new HashSet<string>(fields, StringComparer.OrdinalIgnoreCase);

                while (_position < end)
                {
                    var value = BsonElementReader.Read(this, remaining, _utcDate, out string name, containerDepth, end);

                    // null value means are not selected field
                    if (value != null)
                    {
                        doc[name] = value;

                        // remove from remaining fields
                        remaining?.Remove(name);
                    }
                }

                ENSURE(_position == end, "document element exceeds its declared container boundary");
                ENSURE(this.ReadByte() == 0, "document must end with a null terminator");

                return doc;
            }
            catch (Exception ex)
            {
                return new Result<BsonDocument>(doc, ex);
            }
        }

        /// <summary>
        /// Read an BsonArray from reader
        /// </summary>
        public Result<BsonArray> ReadArray(int containerDepth = 1)
        {
            var arr = new BsonArray();

            try
            {
                if (this.IsDeeperNesting(containerDepth))
                {
                    DeepContainerReader.ReadInto(this, arr, _utcDate, containerDepth);
                    return arr;
                }

                var length = this.ReadInt32();
                ENSURE(length >= 5 && length <= MAX_DOCUMENT_SIZE,
                    "array length must include its header and terminator and stay within the document limit");
                var end = (long)_position + length - 5;
                ENSURE(end <= int.MaxValue, "array length exceeds the supported buffer range");

                while (_position < end)
                {
                    var value = BsonElementReader.Read(this, null, _utcDate, out string name, containerDepth, end);
                    arr.Add(value);
                }

                ENSURE(_position == end, "array element exceeds its declared container boundary");
                ENSURE(this.ReadByte() == 0, "array must end with a null terminator");

                return arr;
            }
            catch (Exception ex)
            {
                return new Result<BsonArray>(arr, ex);
            }
        }

        private bool IsDeeperNesting(int containerDepth)
        {
            if (containerDepth <= MAX_BSON_NESTING_DEPTH)
            {
                // a thread with a small stack stops recursing earlier
                return containerDepth % STACK_CHECK_INTERVAL == 0 && !NestingGuard.HasStack();
            }

            this.EnsureNesting(containerDepth);
            return true;
        }

        internal void EnsureNesting(int containerDepth) =>
            ENSURE(containerDepth <= MAX_BSON_NESTING_DEPTH || this.AllowDeeperNesting, "BSON nesting depth exceeds the supported limit");

        internal void SkipDocument(int containerDepth) => this.SkipContainer(containerDepth);

        internal void SkipArray(int containerDepth) => this.SkipContainer(containerDepth);

        private void SkipContainer(int containerDepth)
        {
            if (this.IsDeeperNesting(containerDepth))
            {
                DeepContainerReader.Skip(this, containerDepth);
                return;
            }

            var length = this.ReadInt32();
            ENSURE(length >= 5 && length <= MAX_DOCUMENT_SIZE,
                "BSON container length must include its header and terminator and stay within the document limit");
            var end = (long)_position + length - 5;
            ENSURE(end <= int.MaxValue, "BSON container length exceeds the supported buffer range");

            while (_position < end)
            {
                var type = this.ReadByte();
                ENSURE(type != 0, "unexpected terminator inside BSON container");
                BsonElementReader.SkipCString(this);
                BsonElementReader.SkipValue(this, type, containerDepth, end);
            }

            ENSURE(_position == end, "BSON element exceeds its declared container boundary");
            ENSURE(this.ReadByte() == 0, "BSON container must end with a null terminator");
        }
    }
}
