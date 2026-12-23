using System;

namespace LiteDB.Engine
{
    internal partial class BufferReader
    {
        private CompactDocumentReader _compact;

        /// <summary>Cursor for compact payloads at this reader's position, created once per reader.</summary>
        internal CompactDocumentReader Compact => _compact ??= new CompactDocumentReader(this);

        /// <summary>Build a decimal from its stored parts, refusing invalid flags.</summary>
        internal static Decimal ToDecimal(int a, int b, int c, int d)
        {
            var scale = (byte)((d >> 16) & 0xFF);

            if ((d & 0x7F00FFFF) != 0 || scale > 28)
            {
                throw new ArgumentException("Invalid decimal flags in BSON value.");
            }

            return new Decimal(a, b, c, (d & unchecked((int)0x80000000)) != 0, scale);
        }

        /// <summary>Decode text that must be valid UTF-8, without copying it first when it is contiguous.</summary>
        internal string ReadStrictString(int count)
        {
            if (count == 0) return string.Empty;

            if (this.TryGetContiguousSpan(count, out _))
            {
                var value = StorageSchema.Utf8.GetString(_current.Array, _current.Offset + _currentPosition, count);
                this.MoveForward(count);
                return value;
            }

            var rented = _bufferPool.Rent(count);
            try
            {
                this.Read(rented, 0, count);
                return StorageSchema.Utf8.GetString(rented, 0, count);
            }
            finally
            {
                _bufferPool.Return(rented, true);
            }
        }

        /// <summary><see cref="ReadStrictString"/> through <see cref="FieldNames"/> when one is set.</summary>
        internal string ReadStrictName(int count)
        {
            if (count == 0 || FieldNames == null || !this.TryGetContiguousSpan(count, out _)) return this.ReadStrictString(count);

            var name = FieldNames.Read(_current.Array, _current.Offset + _currentPosition, count);
            this.MoveForward(count);
            return name;
        }

        /// <summary>Skip and validate text in the current segment. False when it continues in another one.</summary>
        internal bool TrySkipStrictString(int count)
        {
            // Empty text can end the payload, where no current segment is left.
            if (count == 0) return true;
            if (!this.TryGetContiguousSpan(count, out _)) return false;

            // The throwing decoder fallback makes counting a complete validation.
            StorageSchema.Utf8.GetCharCount(_current.Array, _current.Offset + _currentPosition, count);
            this.MoveForward(count);
            return true;
        }

        /// <summary>Skip text, refusing what <see cref="ReadStrictString"/> refuses.</summary>
        internal void SkipStrictString(int count)
        {
            if (this.TrySkipStrictString(count)) return;

            var rented = _bufferPool.Rent(count);
            try
            {
                this.Read(rented, 0, count);
                StorageSchema.Utf8.GetCharCount(rented, 0, count);
            }
            finally
            {
                _bufferPool.Return(rented, true);
            }
        }
    }
}
