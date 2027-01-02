namespace LiteDB
{
    internal partial class BsonExpressionMethods
    {
        /// <summary>
        /// Refuse a query that needs a value of the application which could not be computed.
        /// </summary>
        public static BsonValue NOT_CAPTURED(BsonValue reason) => throw LiteException.NotCaptured(reason.AsString);
    }
}
