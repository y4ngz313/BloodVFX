using System;
using System.Text;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// Bounds-checked little-endian reader over one received payload (#1301). Plain BCL.
    ///
    /// <para>Opened only through <see cref="TryOpen"/>, which rejects an empty payload, a length
    /// past the buffer, a length past the kind's ceiling, and a wrong schema byte. Every read is a
    /// <c>Try</c>: reading past the end fails, and the failure is sticky, so a handler that checks
    /// only its last read still cannot act on a truncated payload.</para>
    ///
    /// <para>A mutable struct: pass it by <c>ref</c>. It views the receive buffer without copying,
    /// so it is valid only during the handler call that received it.</para>
    /// </summary>
    internal struct BloodFXWireReader
    {
        private readonly byte[] _buffer;
        private readonly int _length;
        private int _position;
        private bool _failed;

        private BloodFXWireReader(byte[] buffer, int length)
        {
            _buffer = buffer;
            _length = length;
            _position = 1;
            _failed = false;
        }

        /// <summary>
        /// Opens <paramref name="length"/> bytes of <paramref name="buffer"/> as one payload,
        /// positioned after the schema byte. False (and a failed reader) when the payload is empty,
        /// longer than the buffer or than <paramref name="maxPayloadBytes"/>, or starts with a
        /// schema byte other than <paramref name="expectedSchema"/>.
        /// </summary>
        internal static bool TryOpen(
            byte[] buffer, int length, int maxPayloadBytes, byte expectedSchema, out BloodFXWireReader reader)
        {
            if (buffer == null || length < 1 || length > buffer.Length || length > maxPayloadBytes
                || buffer[0] != expectedSchema)
            {
                reader = default;
                reader._failed = true;
                return false;
            }

            reader = new BloodFXWireReader(buffer, length);
            return true;
        }

        /// <summary>True once any read failed (or the reader was never opened).</summary>
        internal bool Failed => _failed || _buffer == null;

        /// <summary>Unread bytes; zero once failed.</summary>
        internal int Remaining => Failed ? 0 : _length - _position;

        /// <summary>
        /// True when every byte was consumed and nothing failed. Fixed-layout decoders require it,
        /// so trailing bytes count as malformed rather than being ignored.
        /// </summary>
        internal bool IsAtEnd => !Failed && _position == _length;

        internal bool TryReadByte(out byte value)
        {
            if (!Take(1))
            {
                value = 0;
                return false;
            }

            value = _buffer[_position - 1];
            return true;
        }

        /// <summary>Strict: only 0 and 1 are booleans; any other byte fails the reader.</summary>
        internal bool TryReadBool(out bool value)
        {
            value = false;
            if (!TryReadByte(out byte raw))
                return false;

            if (raw > 1)
            {
                _failed = true;
                return false;
            }

            value = raw == 1;
            return true;
        }

        internal bool TryReadUInt16(out ushort value)
        {
            if (!Take(2))
            {
                value = 0;
                return false;
            }

            int start = _position - 2;
            value = (ushort)(_buffer[start] | (_buffer[start + 1] << 8));
            return true;
        }

        internal bool TryReadInt32(out int value)
        {
            bool ok = TryReadUInt32(out uint raw);
            value = unchecked((int)raw);
            return ok;
        }

        internal bool TryReadUInt32(out uint value)
        {
            if (!Take(4))
            {
                value = 0;
                return false;
            }

            int start = _position - 4;
            value = _buffer[start]
                | ((uint)_buffer[start + 1] << 8)
                | ((uint)_buffer[start + 2] << 16)
                | ((uint)_buffer[start + 3] << 24);
            return true;
        }

        internal bool TryReadUInt64(out ulong value)
        {
            if (!Take(8))
            {
                value = 0;
                return false;
            }

            int start = _position - 8;
            ulong result = 0;
            for (int i = 7; i >= 0; i--)
                result = (result << 8) | _buffer[start + i];

            value = result;
            return true;
        }

        internal bool TryReadSingle(out float value)
        {
            bool ok = TryReadUInt32(out uint raw);
            value = BitConverter.Int32BitsToSingle(unchecked((int)raw));
            return ok;
        }

        /// <summary>
        /// Reads a string written by <see cref="BloodFXWireWriter.WriteString"/>. Fails when the
        /// byte count exceeds <paramref name="maxBytes"/> or the bytes remaining, so a hostile
        /// length prefix can neither over-allocate nor read past the payload.
        /// </summary>
        internal bool TryReadString(int maxBytes, out string value)
        {
            value = string.Empty;
            if (!TryReadUInt16(out ushort count))
                return false;

            if (count > maxBytes || count > _length - _position)
            {
                _failed = true;
                return false;
            }

            value = count == 0 ? string.Empty : Encoding.UTF8.GetString(_buffer, _position, count);
            _position += count;
            return true;
        }

        private bool Take(int count)
        {
            if (Failed || _length - _position < count)
            {
                _failed = true;
                return false;
            }

            _position += count;
            return true;
        }
    }
}
