using System;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// How the grabbable head (#1301) fits its pickup box and resting height to the head mesh this
    /// peer built it from. Plain BCL so the regression suite executes the same arithmetic.
    ///
    /// <para>The mesh is centred on the head's root, so the box is centred too and each side is the
    /// mesh's side in the root's frame plus <see cref="MarginMetres"/>, kept between
    /// <see cref="MinSideMetres"/> (still easy to aim at) and <see cref="MaxSideMetres"/> (a broken
    /// mesh cannot make a head that blocks a doorway's grab ray). <c>Item.verticalOffset</c> is
    /// what vanilla adds to the floor hit when the item falls or is dropped
    /// (GrabbableObject.cs:203, :1076), so half the mesh height plus a hair rests the head on the
    /// floor instead of through it.</para>
    /// </summary>
    internal static class BloodFXHeadBodyFit
    {
        internal const float MarginMetres = 0.05f;
        internal const float MinSideMetres = 0.25f;
        internal const float MaxSideMetres = 0.8f;
        internal const float FloorClearanceMetres = 0.005f;

        /// <summary>One side of the pickup box for a mesh side of <paramref name="meshSideMetres"/>.</summary>
        internal static float PickupSide(float meshSideMetres)
        {
            return Math.Min(MaxSideMetres, Math.Max(MinSideMetres, meshSideMetres + MarginMetres));
        }

        /// <summary><c>Item.verticalOffset</c> for a centred mesh <paramref name="meshHeightMetres"/> tall.</summary>
        internal static float RestingOffset(float meshHeightMetres)
        {
            return Math.Max(0f, meshHeightMetres) * 0.5f + FloorClearanceMetres;
        }
    }
}
