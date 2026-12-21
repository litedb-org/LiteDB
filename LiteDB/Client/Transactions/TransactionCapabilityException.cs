using System;

namespace LiteDB
{
    /// <summary>An operation a transaction handle does not support, refused before mutation.</summary>
    internal sealed class TransactionCapabilityException : NotSupportedException
    {
        internal TransactionCapabilityException(string message) : base(message) { }
    }
}
