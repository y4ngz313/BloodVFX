using System;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// A plain three-float vector for the Unity-free gib death model (#1301): the positions,
    /// velocities and offsets the host ledger, the piece layout and the gib wire codecs share with
    /// <c>tests/BloodFXGibRegression</c>. The Unity side converts to and from <c>Vector3</c> at
    /// the edge.
    /// </summary>
    internal readonly struct BloodFXGibVec3
    {
        internal readonly float X;
        internal readonly float Y;
        internal readonly float Z;

        internal BloodFXGibVec3(float x, float y, float z)
        {
            X = x;
            Y = y;
            Z = z;
        }

        internal float Magnitude => (float)Math.Sqrt((double)X * X + (double)Y * Y + (double)Z * Z);

        internal bool IsFinite => IsFiniteValue(X) && IsFiniteValue(Y) && IsFiniteValue(Z);

        internal static float Distance(in BloodFXGibVec3 a, in BloodFXGibVec3 b)
        {
            return new BloodFXGibVec3(a.X - b.X, a.Y - b.Y, a.Z - b.Z).Magnitude;
        }

        internal BloodFXGibVec3 Scale(float factor)
        {
            return new BloodFXGibVec3(X * factor, Y * factor, Z * factor);
        }

        /// <summary>
        /// This vector, shortened to <paramref name="maxLength"/> when it is longer. A non-finite
        /// vector becomes zero, so a hostile or broken velocity can never launch anything.
        /// </summary>
        internal BloodFXGibVec3 ClampMagnitude(float maxLength)
        {
            if (!IsFinite)
                return default;

            float length = Magnitude;
            return length > maxLength && length > 0f ? Scale(maxLength / length) : this;
        }

        internal void Write(BloodFXWireWriter writer)
        {
            writer.WriteSingle(X);
            writer.WriteSingle(Y);
            writer.WriteSingle(Z);
        }

        /// <summary>Reads three floats; false (and zero) when any is missing, NaN or infinite.</summary>
        internal static bool TryRead(ref BloodFXWireReader reader, out BloodFXGibVec3 value)
        {
            value = default;
            if (!reader.TryReadSingle(out float x) || !reader.TryReadSingle(out float y) || !reader.TryReadSingle(out float z))
                return false;

            var read = new BloodFXGibVec3(x, y, z);
            if (!read.IsFinite)
                return false;

            value = read;
            return true;
        }

        internal static bool IsFiniteValue(float value)
        {
            return !float.IsNaN(value) && !float.IsInfinity(value);
        }

        public override string ToString()
        {
            return FormattableString.Invariant($"({X:0.##},{Y:0.##},{Z:0.##})");
        }
    }
}
