namespace LiteDB.Engine
{
    /// <summary>
    /// A document of a v7 datafile that an entry of the _id index with another key leads to, or that has the _id of another
    /// document
    /// </summary>
    internal sealed class LateDocumentV7
    {
        public DataBlockV7 Block;

        /// <summary>The entry that leads to it, if there is one</summary>
        public IndexNodeV7 Node;

        public bool Primary;

        /// <summary>Key of the entry, if the document has this _id</summary>
        public BsonValue Key;

        /// <summary>Otherwise the _id of the document</summary>
        public BsonValue Id;

        /// <summary>
        /// What the entry misses if its link is wrong. It is null if that is certain, because the document cannot be its own.
        /// </summary>
        public LossV7 Loss;

        /// <summary>Position in the _id index of the entry that leads to it</summary>
        public int Order;

        /// <summary>It is the document of another entry</summary>
        public bool IsMatched;
    }
}
