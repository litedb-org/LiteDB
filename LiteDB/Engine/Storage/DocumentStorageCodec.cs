using System;
using System.Collections.Generic;
using System.IO;
using LiteDB.Utils;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    /// <summary>The private DataBlock format boundary; public BSON never uses this codec.</summary>
    internal static class DocumentStorageCodec
    {
        /// <summary>
        /// A prepared document. It owns the rented compact payload, so dispose it when the write has
        /// finished or failed. Copies share that payload, whose disposal is idempotent.
        /// </summary>
        internal readonly struct WritePlan : IDisposable
        {
            internal BsonDocument Document { get; }
            internal CompactDocumentBuffer Payload { get; }
            internal int EncodedLength { get; }

            internal WritePlan(BsonDocument document, int length, CompactDocumentBuffer payload = null)
            {
                Document = document;
                Payload = payload;
                EncodedLength = length;
            }

            public void Dispose() => Payload?.Dispose();
        }

        internal static WritePlan PrepareWrite(BsonDocument document, Snapshot snapshot)
        {
            var length = document.GetBytesCount(true);
            if (length > MAX_DOCUMENT_SIZE) throw new LiteException(0, "Document size exceed {0} limit", MAX_DOCUMENT_SIZE);
            if (snapshot.ShouldPrepareCompact(document, length))
            {
                using (var encoder = new CompactDocumentWriter(snapshot.Schemas, snapshot.ObserveShape, length))
                {
                    bool encoded;
                    var encodedLength = 0;
                    try { encoded = encoder.TryEncode(document, out encodedLength); }
                    catch (NotSupportedException) { encoded = false; }
                    catch (System.Text.EncoderFallbackException) { encoded = false; }
                    if (encoded && encodedLength + 8 < length)
                    {
                        snapshot.ObserveCompactResult(true);
                        snapshot.CommitSchemas(encoder.Pending);
                        return new WritePlan(document, encodedLength, encoder.DetachBuffer());
                    }
                    snapshot.ObserveCompactResult(false);
                }
            }
            return new WritePlan(document, length);
        }

        internal static void Write(WritePlan plan, BufferWriter writer)
        {
            if (plan.Payload == null) writer.WriteDocument(plan.Document, false);
            else plan.Payload.CopyTo(writer);
        }

        internal static Result<BsonDocument> Read(BufferReader reader, HashSet<string> fields = null,
            Func<SchemaCatalog> catalog = null, bool utcDate = false, string collection = null, PageAddress address = default)
        {
            var discriminator = reader.ReadInt32();
            if (discriminator >= 5) return reader.ReadDocument(fields, storedLength: discriminator);
            var decoder = new CompactDocumentDecoder(fields);
            reader.Compact.Read(discriminator, catalog, utcDate, collection, address, ref decoder);
            return decoder.Result;
        }

        /// <summary>Read the mapped fields of a document. Refuses what <see cref="Read"/> refuses for the whole document.</summary>
        internal static void ReadMapped(BufferReader reader, MappedValues values,
            Func<SchemaCatalog> catalog, bool utcDate, string collection, PageAddress address)
        {
            var discriminator = reader.ReadInt32();
            if (discriminator >= 5)
            {
                MappedBsonDecoder.Read(reader, discriminator, utcDate, values);
                return;
            }
            var decoder = new MappedCompactDecoder(values);
            reader.Compact.Read(discriminator, catalog, utcDate, collection, address, ref decoder);
        }

        /// <summary>Failures that mean the stored payload, its schema or its blocks cannot be read.</summary>
        internal static bool IsDamage(Exception ex) => ex is InvalidDataException || ex is LiteException || ex is IOException || ex is ArgumentException || ex is InvalidOperationException || ex is InvalidCastException || ex is NullReferenceException || ex is IndexOutOfRangeException;

        internal static LiteException Corrupt(Exception ex, string collection, uint schema, PageAddress address)
        {
            Reachability.Sometimes("refusal:compact-document-corrupt");
            return new LiteException(LiteException.CORRUPT_DOCUMENT, ex, "Corrupt compact document in collection '{0}', schema {1}, address {2}: {3}", collection, schema, address, ex.Message);
        }
    }
}
