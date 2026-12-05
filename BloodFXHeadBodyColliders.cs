using System;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// Which colliders the grabbable head (#1301) lets GrabbableObject keep as prop colliders. Plain
    /// BCL so the regression suite executes the same rule <c>BloodFXHeadBody.Start</c> applies.
    ///
    /// <para>GrabbableObject.Start snapshots <c>GetComponentsInChildren&lt;Collider&gt;()</c>
    /// (GrabbableObject.cs:112) and EnablePhysics later sets <c>enabled</c> on every entry
    /// (:220-229). That gather also returns a disabled collider and one whose deferred
    /// <c>Destroy</c> has not run yet, which is what the head visual's kit collider is when Start
    /// runs: <c>BloodFXHeadBody.StripPhysics</c> may not destroy it immediately, because on the
    /// host's own landmine death the head spawns inside the mine's trigger callback. So the head
    /// drops that collider from the snapshot itself, whenever Unity gets round to the Destroy, and
    /// keeps the pickup box on its root and the template's ScanNode child.</para>
    /// </summary>
    internal static class BloodFXHeadBodyColliders
    {
        /// <summary>
        /// The entries of <paramref name="colliders"/>, in order, that are alive and not under
        /// <paramref name="visual"/> (null when the head has no visual). Returns the same array when
        /// it drops nothing, otherwise a new one.
        /// </summary>
        internal static TCollider[] KeepOwn<TCollider, TNode>(
            TCollider[] colliders,
            TNode visual,
            Func<TCollider, bool> isAlive,
            Func<TCollider, TNode, bool> isUnder)
            where TCollider : class
            where TNode : class
        {
            if (colliders == null)
                return null;

            int kept = 0;
            for (int i = 0; i < colliders.Length; i++)
            {
                if (Keeps(colliders[i], visual, isAlive, isUnder))
                    kept++;
            }

            if (kept == colliders.Length)
                return colliders;

            var result = new TCollider[kept];
            int next = 0;
            for (int i = 0; i < colliders.Length; i++)
            {
                if (Keeps(colliders[i], visual, isAlive, isUnder))
                    result[next++] = colliders[i];
            }

            return result;
        }

        private static bool Keeps<TCollider, TNode>(
            TCollider collider, TNode visual, Func<TCollider, bool> isAlive, Func<TCollider, TNode, bool> isUnder)
            where TCollider : class
            where TNode : class
        {
            if (collider == null || !isAlive(collider))
                return false;

            return visual == null || !isUnder(collider, visual);
        }
    }
}
