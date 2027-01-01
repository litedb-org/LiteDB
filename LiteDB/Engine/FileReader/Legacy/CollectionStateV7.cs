using System.Collections.Generic;

namespace LiteDB.Engine
{
    /// <summary>
    /// Progress of the collection that is being read
    /// </summary>
    internal sealed class CollectionStateV7
    {
        // number of documents that one row names
        private const int MAX_UNLISTED = 100;

        private readonly List<string> _unlisted = new List<string>();
        private long _unlistedCount;

        public string Collection;
        public BlockSetV7 Returned = new BlockSetV7();
        public HashSet<uint> Chains = new HashSet<uint>();
        public BlockSetV7 LostAddresses = new BlockSetV7();
        public List<LossV7> Losses = new List<LossV7>();
        public long Count;

        // content that was read and refused, and the reason. Many entries can lead to it.
        public Dictionary<AddressV7, string> RefusedContents = new Dictionary<AddressV7, string>();

        // documents that are in the file and in the right place, but not in the result
        public long Refused;
        public RecoveryV7 Recovery;

        // ids of returned documents that have no _id index entry with this key
        public HashSet<BsonValue> ExtraIds = new HashSet<BsonValue>(IdComparerV7.Instance);

        // keys that several entries have, and that were read
        public HashSet<BsonValue> Repeated = new HashSet<BsonValue>(IdComparerV7.Instance);

        // documents that only their own index entry confirms, although parts of other indexes are lost
        public int Unproven;
        public string FirstUnproven;

        // documents that lost a field, because the name of another one differs only in case
        public int LostFields;
        public string FirstLostField;

        public void AddUnproven(DataBlockV7 block, ContentV7 content)
        {
            this.FirstUnproven = this.FirstUnproven ?? $"{block.Position} (_id {ReportV7.Shorten(content.Id)})";
            this.Unproven++;
        }

        /// <summary>
        /// A field of the document is left out, because the name of another one differs only in case
        /// </summary>
        public void AddLostField(DataBlockV7 block, ContentV7 content)
        {
            this.FirstLostField = this.FirstLostField ?? $"the one at {block.Position} (_id {ReportV7.Shorten(content.Id)}) with `{ReportV7.Shorten(content.LostField)}`";
            this.LostFields++;
        }

        /// <summary>
        /// The link of the entry led behind the end of the file, and was repaired
        /// </summary>
        public void ReportLink(ReportV7 report, IndexNodeV7 node, DataBlockV7 block, bool primary) => report.Add(this.Collection, node.Position.PageID, PageType.Index,
            $"The document of {LossV7.Describe(node, primary)} was read at {block.Position}, because its link to {node.DamagedLink} leads behind the end of the file");

        /// <summary>
        /// A document was read through another index, and no entry of the _id index is known to be lost
        /// </summary>
        public void AddUnlisted(DataBlockV7 block, ContentV7 content)
        {
            if (_unlisted.Count < MAX_UNLISTED) _unlisted.Add($"{block.Position} (_id {ReportV7.Shorten(content.Id)})");

            _unlistedCount++;
        }

        /// <summary>
        /// Report what is known about several documents together
        /// </summary>
        public void Report(ReportV7 report)
        {
            if (this.LostFields > 0)
            {
                report.Add(this.Collection, 0, PageType.Data, $"{this.LostFields} document(s) of collection `{this.Collection}` have fields whose names differ only in case. This version keeps one of them. The first is {this.FirstLostField}");
            }

            if (_unlistedCount > 0)
            {
                report.Add(this.Collection, 0, PageType.Index, $"{_unlistedCount} document(s) of collection `{this.Collection}` were read through another index, but the _id index does not have them. Its entries are lost, or v4 did not finish deleting the documents: {string.Join(", ", _unlisted)}{(_unlistedCount > _unlisted.Count ? " and others" : "")}");
            }
        }

        public bool IsChunks => this.Collection == "_chunks";
    }
}
