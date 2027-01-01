using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

using static LiteDB.Constants;

namespace LiteDB.Engine
{
    /// <summary>
    /// What is known about a data block. The document is not kept after its first use.
    /// </summary>
    internal sealed class ContentV7
    {
        public BsonDocument Document;
        public BsonValue Id;
        public DocumentBytesV7 Bytes;
        public Exception Error;

        /// <summary>
        /// The error is about another document that was read before, not about this content
        /// </summary>
        public bool IsTaken;

        /// <summary>
        /// A field that this version cannot keep, because the name of another one differs only in case
        /// </summary>
        public string LostField;
    }

    /// <summary>
    /// Decodes the documents of a v7 datafile, and remembers the _id of those that can be asked for again
    /// </summary>
    internal sealed class ContentReaderV7
    {
        private static readonly TimeSpan _millisecond = TimeSpan.FromMilliseconds(1);

        private readonly DataReaderV7 _data;

        // ids of blocks that can be asked for again, so that no document is decoded for each entry that leads to it
        private readonly Dictionary<AddressV7, ContentV7> _known = new Dictionary<AddressV7, ContentV7>();

        // extend pages of complete documents that do not name the page before them
        private readonly HashSet<uint> _joined = new HashSet<uint>();

        // _id => first extend page of a document that no data block leads to, or 0 if there are several
        private Dictionary<BsonValue, uint> _lostStarts;

        public ContentReaderV7(DataReaderV7 data)
        {
            _data = data;
        }

        /// <summary>
        /// Decode a document
        /// </summary>
        public ContentV7 Read(DataBlockV7 block, BsonValue wanted)
        {
            var content = new ContentV7();

            try
            {
                content.Bytes = _data.Read(block);

                if (content.Bytes.Data == null)
                {
                    content.Id = wanted;
                    return content;
                }

                content.Document = BsonSerializer.DeserializeStored(content.Bytes.Data, utcDate: true);

                content.LostField = FieldNamesV7.FindLost(content.Bytes.Data, content.Document, out var exactId);

                // the index of v4 has the field in exactly this spelling
                if (exactId is object)
                {
                    content.Document.Remove("_id");
                    content.Document["_id"] = exactId;
                }

                var id = content.Document["_id"];

                if (id.Type <= BsonType.Null || id.Type >= BsonType.MaxValue) throw PageV7.Damaged($"its _id has type {id.Type}");

                var length = IndexNode.GetKeyLength(id, true);

                if (length > MAX_INDEX_KEY_LENGTH) throw PageV7.Damaged($"its _id has {length} bytes, more than an index key can have");

                // the first and the last date come without a kind, but the keys of the index are in UTC
                if (id.IsDateTime) id = DateTime.SpecifyKind(id.AsDateTime, DateTimeKind.Utc);

                // the new index shifts a date without a kind by the time zone, and would not find the last one again
                if (id.IsDateTime && id.AsDateTime == DateTime.MaxValue) content.Document["_id"] = id;

                // this version writes the numbers of array elements, and v4 as well: only damaged bytes do not have them
                if (content.Bytes.Length > MAX_DOCUMENT_SIZE / 8)
                {
                    var size = content.Document.GetBytesCount(true);

                    if (size > MAX_DOCUMENT_SIZE) throw PageV7.Damaged($"it has {size} bytes in this version, and the limit is {MAX_DOCUMENT_SIZE}");
                }

                // content with an error has no _id
                content.Id = id;

                _joined.UnionWith(content.Bytes.JoinedPages);
            }
            catch (Exception ex) when (ex is IOException == false && ex is OutOfMemoryException == false)
            {
                content.Document = null;

                // the original exception of nested content can have a long stack trace, for each document
                content.Error = PageV7.Damaged(ReportV7.Shorten(ex.Message, 300));
            }

            return content;
        }

        /// <summary>
        /// All blocks with this key have the same bytes
        /// </summary>
        public static AddressV7 GetContentKey(DataBlockV7 block) =>
            block.IsExtended ? new AddressV7(block.ExtendPageID, ushort.MaxValue) : block.Place;

        public ContentV7 GetKnown(DataBlockV7 block) => _known.TryGetValue(GetContentKey(block), out var content) ? content : null;

        /// <summary>
        /// Get what is known if it tells that the block has no document with the wanted _id. Returns null if the
        /// block must be read.
        /// </summary>
        public ContentV7 GetKnown(DataBlockV7 block, BsonValue wanted)
        {
            var known = this.GetKnown(block);

            if (known == null || known.Error != null) return known;

            return wanted is null || IsSameKey(wanted, known.Id) ? null : known;
        }

        /// <summary>
        /// The link of a data block to its extend pages can be damaged. Find the document with this _id among those that no data
        /// block leads to. Returns null if there is none, or more than one.
        /// </summary>
        public DataBlockV7 FindLostStart(DataBlockV7 block, BsonValue id)
        {
            // a document has at least five bytes, so a block without a link and without bytes lost its link
            if ((block.IsExtended == false && block.Data.Length > 0) || id is null) return null;

            if (_lostStarts == null)
            {
                _lostStarts = new Dictionary<BsonValue, uint>(IdComparerV7.Instance);

                foreach (var pageID in _data.GetLostStarts())
                {
                    var found = this.ReadStart(pageID);

                    if (found is object) _lostStarts[found] = _lostStarts.ContainsKey(found) ? 0 : pageID;
                }
            }

            return _lostStarts.TryGetValue(id, out var start) && start > 0 ? new DataBlockV7 { Position = block.Position, Place = block.Place, ExtendPageID = start, Data = block.Data } : null;
        }

        /// <summary>
        /// Get the _id of the document that starts at an extend page, or null if it cannot be read
        /// </summary>
        public BsonValue ReadStart(uint pageID)
        {
            var content = this.Read(new DataBlockV7 { ExtendPageID = pageID, Data = new byte[0] }, null);

            return content.Error == null ? content.Id : null;
        }

        /// <summary>
        /// The extend page was read as part of a document, although its header does not say so
        /// </summary>
        public bool IsJoined(uint pageID) => _joined.Contains(pageID);

        /// <summary>
        /// Get what is known about the content. Many entries can lead to the same large one.
        /// </summary>
        public ContentV7 ReadOnce(DataBlockV7 block)
        {
            var content = this.GetKnown(block);

            if (content == null) this.Remember(block, content = this.Read(block, null));

            return content;
        }

        public void Remember(DataBlockV7 block, ContentV7 content)
        {
            if (content.IsTaken) return;

            var bytes = new DocumentBytesV7 { Length = content.Bytes?.Length ?? 0, IsDoubtful = content.Bytes?.IsDoubtful == true };

            _known[GetContentKey(block)] = new ContentV7 { Id = content.Id, Bytes = bytes, Error = content.Error };
        }

        /// <summary>
        /// Convert the _id of a file chunk into the format of v5
        /// </summary>
        public static bool TryConvertChunkId(BsonValue id, out BsonValue chunkId)
        {
            chunkId = null;

            if (id.IsString == false) return false;

            var parts = id.AsString.Split('\\');

            // v4 writes five or more digits and nothing else
            if (parts.Length != 2 || parts[1].Any(x => x < '0' || x > '9') || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var n)) return false;

            chunkId = new BsonDocument
            {
                ["f"] = parts[0],
                ["n"] = n
            };

            return IndexNode.GetKeyLength(chunkId, true) <= MAX_INDEX_KEY_LENGTH;
        }

        /// <summary>
        /// Compare the key of an index entry with the _id of a document. An update in v4 can change the type of a
        /// number in the document only.
        /// </summary>
        public static bool IsSameKey(BsonValue key, BsonValue id)
        {
            if (key is null || id is null) return false;

            // the file can come from another time zone
            if (key.IsDateTime && id.IsDateTime && (id.AsDateTime == DateTime.MinValue || id.AsDateTime == DateTime.MaxValue)) return Math.Abs((key.AsDateTime - id.AsDateTime).TotalDays) < 1;

            return (key.Type == id.Type || (key.IsNumber && id.IsNumber)) && key.CompareTo(id, Collation.Binary) == 0;
        }

        /// <summary>
        /// v3 keeps parts of a millisecond in the key and rounds the _id. When v4 writes the index page of a v3 file again, it cuts
        /// them off, so the key can be a millisecond lower than the _id.
        /// </summary>
        public static bool IsCutDate(BsonValue key, BsonValue id) => key is object && key.IsDateTime && id.IsDateTime && id.AsDateTime.ToUniversalTime() - key.AsDateTime.ToUniversalTime() == _millisecond;

        /// <summary>
        /// Clocks go back by one hour at the end of daylight saving time. Some time zones had other changes, of up to three hours.
        /// </summary>
        private static bool IsRepeatedTime(TimeSpan difference) =>
            difference != TimeSpan.Zero && difference.Duration() <= TimeSpan.FromHours(3) && difference.Ticks % TimeSpan.FromMinutes(15).Ticks == 0;

        private static bool IsEqualDecimal(BsonValue key, BsonValue id)
        {
            try
            {
                return key.Type != id.Type && Convert.ToDecimal(key.RawValue, CultureInfo.InvariantCulture) == Convert.ToDecimal(id.RawValue, CultureInfo.InvariantCulture);
            }
            catch (OverflowException)
            {
                return false;
            }
        }

        /// <summary>
        /// Values that v4 stores or compares in such a way that key and _id differ in a healthy file
        /// </summary>
        public static bool IsEqualInV4(BsonValue key, BsonValue id)
        {
            if (key is null) return false;

            // v4 calls 0.1 as double and as decimal equal, so an update can change the type
            if (key.IsNumber && id.IsNumber) return IsEqualDecimal(key, id);

            if (key.Type != id.Type) return false;

            // v4 calls all arrays equal, so an update can hit the entry of another one
            if (key.IsArray) return true;

            if (key.IsString) return CultureInfo.InvariantCulture.CompareInfo.Compare(key.AsString, id.AsString) == 0;

            if (key.IsDocument)
            {
                var left = key.AsDocument;
                var right = id.AsDocument;

                return left.Count == right.Count && left.All(x => right.TryGetValue(x.Key, out var other) && (IsSameKey(x.Value, other) || IsEqualInV4(x.Value, other)));
            }

            // v4 keeps a date in the index as local time. In the hour that daylight saving time repeats, it is ambiguous, and
            // moves when v4 writes the page again.
            if (key.IsDateTime)
            {
                // a date in a document or an array comes from the index as local time
                var difference = id.AsDateTime.ToUniversalTime() - key.AsDateTime.ToUniversalTime();

                // v3 keeps parts of a millisecond in the key, which are rounded here, and v4 can write the document with a lower _id
                if (difference == -_millisecond) return true;

                if (IsRepeatedTime(difference) || IsRepeatedTime(difference - _millisecond)) return true;
            }

            // the first and the last date are stored without time zone in the document only
            if (key.IsDateTime && (id.AsDateTime.Date == DateTime.MinValue.Date || id.AsDateTime.Date == DateTime.MaxValue.Date))
            {
                return Math.Abs((key.AsDateTime - id.AsDateTime).TotalDays) < 1;
            }

            return false;
        }
    }
}
