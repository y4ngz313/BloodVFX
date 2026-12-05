using System;
using System.Text;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// Fixed-capacity little-endian payload writer for BloodFX named messages (#1301). Plain BCL.
    ///
    /// <para>Never throws for a full buffer: a write that does not fit sets
    /// <see cref="Overflowed"/>, writes nothing, and every later write is skipped too. The
    /// transport refuses to send an overflowed writer, so a payload that grew past its kind's
    /// ceiling is dropped whole rather than sent truncated.</para>
    ///
    /// <para>One instance is reused across messages: <see cref="Begin"/> rewinds it. Not
    /// thread-safe; main thread only, like every named-message path.</para>
    /// </summary>
    internal sealed class BloodFXWireWriter
    {
        /// <summary>Largest byte bound <see cref="WriteString"/> accepts (the length prefix is a ushort).</summary>
        internal const int MaxStringBytes = ushort.MaxValue;

        private readonly byte[] _buffer;
        private int _length;
        private bool _overflowed;

        internal BloodFXWireWriter(int capacity)
        {
            if (capacity < 1)
                throw new ArgumentOutOfRangeException(nameof(capacity), "A payload needs room for its schema byte.");

            _buffer = new byte[capacity];
        }

        /// <summary>The backing buffer. Bytes past <see cref="Length"/> are stale.</summary>
        internal byte[] Buffer => _buffer;

        internal int Length => _length;

        internal int Capacity => _buffer.Length;

        /// <summary>True once any write did not fit. Cleared only by <see cref="Begin"/>.</summary>
        internal bool Overflowed => _overflowed;

        /// <summary>Rewinds the writer and writes the schema byte every payload starts with.</summary>
        internal void Begin(byte schema)
        {
            _length = 0;
            _overflowed = false;
            WriteByte(schema);
        }

        internal void WriteByte(byte value)
        {
            if (!Reserve(1))
                return;

            _buffer[_length++] = value;
        }

        internal void WriteBool(bool value)
        {
            WriteByte(value ? (byte)1 : (byte)0);
        }

        internal void WriteUInt16(ushort value)
        {
            if (!Reserve(2))
                return;

            _buffer[_length++] = (byte)value;
            _buffer[_length++] = (byte)(value >> 8);
        }

        internal void WriteInt32(int value)
        {
            WriteUInt32(unchecked((uint)value));
        }

        internal void WriteUInt32(uint value)
        {
            if (!Reserve(4))
                return;

            _buffer[_length++] = (byte)value;
            _buffer[_length++] = (byte)(value >> 8);
            _buffer[_length++] = (byte)(value >> 16);
            _buffer[_length++] = (byte)(value >> 24);
        }

        internal void WriteUInt64(ulong value)
        {
            if (!Reserve(8))
                return;

            for (int shift = 0; shift < 64; shift += 8)
                _buffer[_length++] = (byte)(value >> shift);
        }

        /// <summary>IEEE-754 bit pattern, little-endian. NaN and infinities round-trip unchanged.</summary>
        internal void WriteSingle(float value)
        {
            WriteUInt32(unchecked((uint)BitConverter.SingleToInt32Bits(value)));
        }

        /// <summary>
        /// A ushort byte count, then UTF-8. A string longer than <paramref name="maxBytes"/> is cut
        /// at the last whole character that fits, so the receiver never sees a split code point.
        /// Null writes as empty. <paramref name="maxBytes"/> is the bound the reader must pass to
        /// <see cref="BloodFXWireReader.TryReadString"/>.
        /// </summary>
        internal void WriteString(string value, int maxBytes)
        {
            if (maxBytes < 0 || maxBytes > MaxStringBytes)
                throw new ArgumentOutOfRangeException(nameof(maxBytes));

            string text = value ?? string.Empty;
            int chars = FittingCharCount(text, maxBytes, out int bytes);
            if (!Reserve(2 + bytes))
                return;

            int written = chars == 0 ? 0 : Encoding.UTF8.GetBytes(text, 0, chars, _buffer, _length + 2);
            _buffer[_length] = (byte)written;
            _buffer[_length + 1] = (byte)(written >> 8);
            _length += 2 + written;
        }

        /// <summary>
        /// How many leading chars of <paramref name="text"/> encode to at most
        /// <paramref name="maxBytes"/> UTF-8 bytes without splitting a surrogate pair. Mirrors
        /// <see cref="Encoding.UTF8"/>: a lone surrogate encodes as the 3-byte replacement character.
        /// </summary>
        private static int FittingCharCount(string text, int maxBytes, out int bytes)
        {
            bytes = 0;
            int index = 0;
            while (index < text.Length)
            {
                char c = text[index];
                int charBytes;
                int charCount = 1;
                if (c < 0x80)
                {
                    charBytes = 1;
                }
                else if (c < 0x800)
                {
                    charBytes = 2;
                }
                else if (char.IsHighSurrogate(c) && index + 1 < text.Length && char.IsLowSurrogate(text[index + 1]))
                {
                    charBytes = 4;
                    charCount = 2;
                }
                else
                {
                    charBytes = 3;
                }

                if (bytes + charBytes > maxBytes)
                    break;

                bytes += charBytes;
                index += charCount;
            }

            return index;
        }

        private bool Reserve(int count)
        {
            if (_overflowed || _length + count > _buffer.Length)
            {
                _overflowed = true;
                return false;
            }

            return true;
        }
    }
}
