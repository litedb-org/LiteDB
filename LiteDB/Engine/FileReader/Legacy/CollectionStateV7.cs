using System;
using System.Collections.Generic;
using System.Linq;

namespace LiteDB.Engine
{
    /// <summary>
    /// Progress of the collection that <see cref="DocumentReaderV7"/> is reading
    /// </summary>
    internal sealed class CollectionStateV7
    {
        // entries of the _id index whose document can still arrive through other indexes or without one, by their key
        private readonly Dictionary<BsonValue, Queue<LossV7>> _missing = new Dictionary<BsonValue, Queue<LossV7>>();

        public string Collection;
        public long Count;
        public RecoveryV7 Recovery;
        public BlockSetV7 Returned = new BlockSetV7();
        public HashSet<uint> Chains = new HashSet<uint>();
        public BlockSetV7 LostAddresses = new BlockSetV7();
        public List<LossV7> Losses = new List<LossV7>();

        // documents that are in the file and in the right place, but not in the result
        public long Refused;

        // ids of returned documents that have no _id index entry with this key
        public HashSet<BsonValue> ExtraIds = new HashSet<BsonValue>();

        // entries of the _id index that do not lead to their document, in the order of the index
        public List<LossV7> Misses = new List<LossV7>();

        // documents that an entry with another key leads to, in the order of the index
        public List<LateDocumentV7> Misled = new List<LateDocumentV7>();

        // documents whose _id is damaged, or that another one has as well. They come last, so that the upgrade keeps the
        // other one.
        public List<LateDocumentV7> Late = new List<LateDocumentV7>();
        public BlockSetV7 LatePlaces = new BlockSetV7();

        // documents that only their own index entry confirms, although parts of other indexes are lost
        public int Unproven;
        public string FirstUnproven;

        // documents that lost a field, because the name of another one differs only in case
        public int LostFields;
        public string FirstLostField;

        public bool IsChunks => this.Collection == "_chunks";

        public void AddUnproven(DataBlockV7 block, ContentV7 content)
        {
            this.FirstUnproven = this.FirstUnproven ?? $"{block.Position} (_id {ReportV7.Shorten(content.Id)})";
            this.Unproven++;
        }

        public void AddLostField(DataBlockV7 block, ContentV7 content)
        {
            this.FirstLostField = this.FirstLostField ?? $"the one at {block.Position} (_id {ReportV7.Shorten(content.Id)}) with `{ReportV7.Shorten(content.LostField)}`";
            this.LostFields++;
        }

        public void ReportLostFields(ReportV7 report)
        {
            if (this.LostFields == 0) return;

            report.Add(this.Collection, 0, PageType.Data, $"{this.LostFields} document(s) of collection `{this.Collection}` have fields whose names differ only in case. This version keeps one of them. The first is {this.FirstLostField}");
        }

        public void AddLoss(IndexNodeV7 node, bool primary, string reason, Exception error = null, bool isPageLoss = false)
        {
            // several entries of the other indexes can name the same document
            if (this.LostAddresses.Add(node.DataBlock) == false && primary == false) return;

            this.Losses.Add(new LossV7 { Node = node, Primary = primary, Reason = reason, Error = error, IsPageLoss = isPageLoss });
        }

        public void AddMisled(LateDocumentV7 document)
        {
            document.Order = this.Misled.Count;
            this.Misled.Add(document);
        }

        /// <summary>
        /// Sort the losses by their keys. Call it before IsMissing and TakeLoss.
        /// </summary>
        public void CollectMissing()
        {
            foreach (var loss in this.Losses.Where(x => x.IsFound == false))
            {
                var key = loss.Node.ReadKey();

                if (key is null) continue;
                if (_missing.TryGetValue(key, out var losses) == false) _missing[key] = losses = new Queue<LossV7>();

                losses.Enqueue(loss);
            }
        }

        public bool IsMissing(BsonValue id) => _missing.ContainsKey(id);

        /// <summary>
        /// Get an entry of the _id index with this key whose document was not found. It counts as found from now on.
        /// </summary>
        public LossV7 TakeLoss(BsonValue id)
        {
            if (id is null || _missing.TryGetValue(id, out var losses) == false) return null;

            var loss = losses.Dequeue();

            if (losses.Count == 0) _missing.Remove(id);

            loss.IsFound = true;

            return loss;
        }
    }
}
