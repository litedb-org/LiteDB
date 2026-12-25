namespace LiteDB
{
    internal partial class BsonExpressionMethods
    {
        /// <summary>
        /// Return a value that a function converted from text, or refuse the text when the function answered null.
        /// </summary>
        public static BsonValue PARSED(Collation collation, BsonValue value, BsonValue text, BsonValue function) =>
            value.IsNull ? throw LiteException.InvalidText(text, function.AsString, collation) : value;
    }
}
