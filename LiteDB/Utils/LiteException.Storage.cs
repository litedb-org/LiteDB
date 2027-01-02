using LiteDB.Engine;
using System.Text;

namespace LiteDB
{
    public partial class LiteException
    {
        internal static LiteException InvalidNullCharInString()
        {
            return new LiteException(INVALID_NULL_CHAR_STRING, "Invalid null character (\\0) was found in the string");
        }

        internal static LiteException InvalidPageType(PageType pageType, BasePage page)
        {
            var sb = new StringBuilder($"Invalid {pageType} on {page.PageID}. ");

            sb.Append($"Full zero: {page.Buffer.All(0)}. ");
            sb.Append($"Page Type: {page.PageType}. ");
            sb.Append($"Prev/Next: {page.PrevPageID}/{page.NextPageID}. ");
            sb.Append($"UniqueID: {page.Buffer.UniqueID}. ");
            sb.Append($"ShareCounter: {page.Buffer.ShareCounter}. ");

            return new LiteException(0, sb.ToString());
        }

        internal static LiteException InvalidFreeSpacePage(uint pageID, int freeBytes, int length)
        {
            return new LiteException(INVALID_FREE_SPACE_PAGE, $"An operation that would corrupt page {pageID} was prevented. The operation required {length} free bytes, but the page had only {freeBytes} available.");
        }

        internal static LiteException DataTypeNotAssignable(string type1, string type2)
        {
            return new LiteException(DATA_TYPE_NOT_ASSIGNABLE, $"Data type {type1} is not assignable from data type {type2}");
        }
            
        internal static LiteException FileNotEncrypted()
        {
            return new LiteException(NOT_ENCRYPTED, "File is not encrypted.");
        }

        internal static LiteException InvalidPassword()
        {
            return new LiteException(INVALID_PASSWORD, "Invalid password.");
        }

        internal static LiteException IllegalDeserializationType(string typeName)
        {
            return new LiteException(ILLEGAL_DESERIALIZATION_TYPE, $"Illegal deserialization type: {typeName}");
        }

        internal static LiteException InvalidDatafileState(string message)
        {
            return new LiteException(INVALID_DATAFILE_STATE, message);
        }

        internal static LiteException UncheckedDateId(string collection)
        {
            return new LiteException(INVALID_DATAFILE_STATE,
                $"The primary key of collection '{collection}' is damaged and can hold dates under keys of an earlier version, so a new _id with a date " +
                "could exist already. Rebuild the database first.")
            { PreserveStorageOnRefusal = true };
        }

        internal static LiteException InvalidVectorMetadata(string message)
        {
            return new LiteException(INVALID_DATAFILE_STATE, message) { PreserveStorageOnRefusal = true };
        }
    }
}
