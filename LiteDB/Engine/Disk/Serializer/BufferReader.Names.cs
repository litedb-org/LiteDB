using System;

namespace LiteDB.Engine
{
    internal partial class BufferReader
    {
        /// <summary>
        /// Move past a CString if it is exactly <paramref name="name"/> and ends in the current segment. Otherwise
        /// nothing is consumed and <see cref="ReadCString"/> reads it.
        /// </summary>
        internal bool TrySkipCString(byte[] name)
        {
            if (name == null || _isEOF || !this.TryGetContiguousSpan(name.Length + 1, out var stored)) return false;
            if (stored[name.Length] != 0 || !stored.Slice(0, name.Length).SequenceEqual(name)) return false;

            this.MoveForward(name.Length + 1);
            return true;
        }

        /// <summary>Skip a CString, refusing what <see cref="ReadCString"/> refuses. ASCII is not decoded.</summary>
        internal void SkipStrictCString()
        {
            if (!_isEOF)
            {
                for (var position = _currentPosition; position < _current.Count; position++)
                {
                    var value = _current[position];
                    if (value > 127) break;
                    if (value != 0) continue;
                    this.MoveForward(position + 1 - _currentPosition);
                    return;
                }
            }

            this.ReadCString();
        }
    }
}
