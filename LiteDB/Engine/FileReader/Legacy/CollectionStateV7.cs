using System.Collections.Generic;

namespace LiteDB.Engine
{
    /// <summary>
    /// Progress of the collection that is being read
    /// </summary>
    internal sealed class CollectionStateV7
    {
        public string Collection;
        public BlockSetV7 Returned = new BlockSetV7();
        public HashSet<uint> Chains = new HashSet<uint>();
        public BlockSetV7 LostAddresses = new BlockSetV7();
        public List<LossV7> Losses = new List<LossV7>();
        public long Count;

        // documents that are in the file and in the right place, but not in the result
        public long Refused;
        public RecoveryV7 Recovery;

        // ids of returned documents that have no _id index entry with this key
        public HashSet<BsonValue> ExtraIds = new HashSet<BsonValue>();

        // keys that several entries have, and that were read
        public HashSet<BsonValue> Repeated = new HashSet<BsonValue>();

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

        public bool IsChunks => this.Collection == "_chunks";
    }
}
