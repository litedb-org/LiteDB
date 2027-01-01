namespace LiteDB.Engine
{
    /// <summary>
    /// An index in the list of a v4 collection page
    /// </summary>
    internal sealed class CollectionIndexV7
    {
        public int Slot { get; set; }
        public string Name { get; set; }
        public string Expression { get; set; }

        /// <summary>
        /// 1 for a unique index and 0 for others. Any other value is damaged.
        /// </summary>
        public byte UniqueFlag { get; set; }

        public bool IsUnique => this.UniqueFlag == 1;

        /// <summary>
        /// Values that v4 never writes. If the list of indexes is damaged as well, the length of the name can be wrong, and with it the
        /// expression.
        /// </summary>
        public bool HasWrongValues => this.UniqueFlag > 1 || this.Head.PageID < 2 || this.Tail.PageID < 2;

        public AddressV7 Head { get; set; }
        public AddressV7 Tail { get; set; }
    }
}
