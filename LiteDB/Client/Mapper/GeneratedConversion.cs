using System;

namespace LiteDB
{
    /// <summary>
    /// Conversions of stored values for source-generated entity maps. Only generated code should use this type.
    /// </summary>
    public static class GeneratedConversion
    {
        /// <summary>Converts a stored value, and names the member if that is not possible.</summary>
        /// <typeparam name="T">The type of the member.</typeparam>
        /// <param name="value">The stored value. It is not null.</param>
        /// <param name="member">The entity type and the member, for the message of the exception.</param>
        /// <param name="convert">Converts the value, or throws.</param>
        /// <exception cref="LiteException">The conversion failed.</exception>
        public static T Read<T>(BsonValue value, string member, Func<BsonValue, T> convert)
        {
            Utils.Reachability.Sometimes("api:GeneratedConversion.Read");
            try
            {
                return convert(value);
            }
            catch (Exception error)
            {
                throw BsonMapper.DeserializeMemberFailure(member, error, value);
            }
        }

        /// <summary>Reads a number that has no fraction and is in the range of <see cref="int"/>.</summary>
        /// <param name="value">The stored value.</param>
        /// <exception cref="InvalidCastException">The value is not a number, or it has a fraction.</exception>
        /// <exception cref="OverflowException">The number is out of range.</exception>
        public static int ToInt32(BsonValue value)
        {
            Utils.Reachability.Sometimes("api:GeneratedConversion.ToInt32");
            return value.RawValue is int number ? number : checked((int)ToInt64(value));
        }

        /// <summary>Reads a number that has no fraction and is in the range of <see cref="long"/>.</summary>
        /// <param name="value">The stored value.</param>
        /// <exception cref="InvalidCastException">The value is not a number, or it has a fraction.</exception>
        /// <exception cref="OverflowException">The number is out of range.</exception>
        public static long ToInt64(BsonValue value)
        {
            Utils.Reachability.Sometimes("api:GeneratedConversion.ToInt64");
            return value.RawValue switch
            {
                long number => number,
                int number => number,
                double number when checked((long)number) == number => (long)number,
                decimal number when decimal.Truncate(number) == number => decimal.ToInt64(number),
                _ => throw Inexact(value, "Int64")
            };
        }

        /// <summary>Reads a number that <see cref="double"/> can hold without a change.</summary>
        /// <param name="value">The stored value.</param>
        /// <exception cref="InvalidCastException">The value is not a number, or it would change.</exception>
        /// <exception cref="OverflowException">The number is out of range.</exception>
        public static double ToDouble(BsonValue value)
        {
            Utils.Reachability.Sometimes("api:GeneratedConversion.ToDouble");
            return value.RawValue switch
            {
                double number => number,
                int number => number,
                long number when checked((long)(double)number) == number => number,
                decimal number when (decimal)(double)number == number => (double)number,
                _ => throw Inexact(value, "Double")
            };
        }

        /// <summary>Reads a number that <see cref="decimal"/> can hold without a change.</summary>
        /// <param name="value">The stored value.</param>
        /// <exception cref="InvalidCastException">The value is not a number, or it would change.</exception>
        /// <exception cref="OverflowException">The number is out of range.</exception>
        public static decimal ToDecimal(BsonValue value)
        {
            Utils.Reachability.Sometimes("api:GeneratedConversion.ToDecimal");
            return value.RawValue switch
            {
                decimal number => number,
                int number => number,
                long number => number,
                double number when (double)(decimal)number == number => (decimal)number,
                _ => throw Inexact(value, "Decimal")
            };
        }

        private static InvalidCastException Inexact(BsonValue value, string type) =>
            new InvalidCastException($"The stored {value.Type} cannot be read as {type} without a change.");
    }
}
