using System;
using System.Collections.Generic;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>One live head as the host's round-end tally sees it.</summary>
    internal readonly struct BloodFXHeadBodyState
    {
        /// <summary>The dead player's slot the head stands for.</summary>
        internal readonly int Slot;

        /// <summary>
        /// The head's parent is <c>StartOfRound.elevatorTransform</c>. Stale while the head is held:
        /// a grab keeps the parent it found (PlayerControllerB.GrabObjectClientRpc reparents only
        /// from elsewhere, PlayerControllerB.cs:2581-2593), so a head picked up in the ship keeps
        /// it while carried out.
        /// </summary>
        internal readonly bool ParentedToShip;

        /// <summary>
        /// <c>GrabbableObject.isInElevator</c>: set on drop, grab and place (PlayerControllerB.SetItemInElevator),
        /// and kept current with the holder while carried (SetHeldObjectInShip, PlayerControllerB.cs:4387-4396).
        /// </summary>
        internal readonly bool InElevator;

        /// <summary>The head's position is inside <c>StartOfRound.shipBounds</c>.</summary>
        internal readonly bool InsideShipBounds;

        /// <summary><c>GrabbableObject.isHeld</c> (pocketed included).</summary>
        internal readonly bool Held;

        /// <summary>The holder's <c>PlayerControllerB.isInElevator</c>; meaningful only when <see cref="Held"/>.</summary>
        internal readonly bool HolderInElevator;

        /// <summary>
        /// An enemy holds the head: a hoarder bug between its grab and its drop
        /// (<c>GrabItemFromEnemy</c> to <c>DiscardItemFromEnemy</c>). Stays set when the bug is
        /// despawned holding it, as at round end, where every enemy goes before the tally.
        /// </summary>
        internal readonly bool HeldByEnemy;

        /// <summary>
        /// An enemy carried the head since a player last held it. The bug's grab and drop update
        /// neither <c>isInElevator</c> nor <c>isInShipRoom</c> and drop the head under
        /// <c>propsContainer</c> (HoarderBugAI.cs:896-945), so the elevator flag and ship parent are
        /// stale until a player picks the head up again; only a drop inside <c>shipBounds</c> is put
        /// on the ship by the head itself (BloodFXHeadBody.RideShipIfDroppedAboard), and that head
        /// rides the ship and so stays inside the bounds.
        /// </summary>
        internal readonly bool MovedByEnemy;

        /// <summary>The head's tag says nobody may pick it up (<see cref="BloodFXHeadBodyTag.NoPickup"/>): its body counts as lost.</summary>
        internal readonly bool NoPickup;

        internal BloodFXHeadBodyState(
            int slot,
            bool parentedToShip,
            bool inElevator,
            bool insideShipBounds,
            bool held,
            bool holderInElevator,
            bool heldByEnemy,
            bool movedByEnemy,
            bool noPickup)
        {
            Slot = slot;
            ParentedToShip = parentedToShip;
            InElevator = inElevator;
            InsideShipBounds = insideShipBounds;
            Held = held;
            HolderInElevator = holderInElevator;
            HeldByEnemy = heldByEnemy;
            MovedByEnemy = movedByEnemy;
            NoPickup = noPickup;
        }

        /// <summary>
        /// The vanilla body rule applied to a head: DeadBodyInfo.isInShip is
        /// <c>parentedToShip || (grabBodyObject held by a player who isInElevator)</c>
        /// (DeadBodyInfo.cs:245), and the departure sweep adds a body inside <c>shipBounds</c>
        /// (ElevatorAnimationEvents.SetBodiesKinematic, :118-126, run from ElevatorFullyRunning).
        /// The ship parent counts only for a head lying there, not for one being carried.
        ///
        /// <para>Enemy carry, as for a body: one a bug holds is attached to it, which clears
        /// <c>parentedToShip</c> (DeadBodyInfo.cs:394-398), so it is not in the ship; one a bug
        /// dropped is in the ship exactly when it lies inside <c>shipBounds</c>, which re-parents it
        /// on its next LateUpdate (:370-374). A head a bug moved and no player has held since
        /// therefore counts by the ship bounds alone, its stale flags ignored.</para>
        /// </summary>
        internal bool IsInsured
        {
            get
            {
                if (HeldByEnemy)
                    return false;

                if (MovedByEnemy && !Held)
                    return InsideShipBounds;

                return (ParentedToShip && !Held) || InElevator || InsideShipBounds || (Held && HolderInElevator);
            }
        }
    }

    /// <summary>
    /// How many recovered bodies the heads add to vanilla's insured count (#1301). The host adds it
    /// to <c>StartOfRound.GetBodiesInShip</c>, whose result reaches every peer through
    /// <c>EndOfGameClientRpc(bodiesInsured)</c> and <c>HUDManager.ApplyPenalty</c>: an insured
    /// body costs 8% of the credits instead of 20%. Plain BCL.
    /// </summary>
    internal static class BloodFXHeadBodyTally
    {
        /// <summary>
        /// Distinct slots that are dead now, have at least one insured head nobody was barred from
        /// picking up, and have no vanilla body already counted (<paramref name="slotHasInsuredBody"/>).
        /// Never more than one per slot, so the insured count cannot pass the dead count because of
        /// heads: ApplyPenalty does not clamp, and an extra insured body would charge another 8%.
        /// </summary>
        internal static int CountAdded(
            IReadOnlyList<BloodFXHeadBodyState> heads, Predicate<int> slotIsDead, Predicate<int> slotHasInsuredBody)
        {
            if (heads == null)
                return 0;

            int added = 0;
            for (int i = 0; i < heads.Count; i++)
            {
                BloodFXHeadBodyState head = heads[i];
                if (!Counts(head, slotIsDead, slotHasInsuredBody) || CountedEarlier(heads, i, slotIsDead, slotHasInsuredBody))
                    continue;

                added++;
            }

            return added;
        }

        private static bool Counts(in BloodFXHeadBodyState head, Predicate<int> slotIsDead, Predicate<int> slotHasInsuredBody)
        {
            return head.Slot >= 0
                && !head.NoPickup
                && head.IsInsured
                && slotIsDead(head.Slot)
                && !slotHasInsuredBody(head.Slot);
        }

        private static bool CountedEarlier(
            IReadOnlyList<BloodFXHeadBodyState> heads, int index, Predicate<int> slotIsDead, Predicate<int> slotHasInsuredBody)
        {
            int slot = heads[index].Slot;
            for (int j = 0; j < index; j++)
            {
                if (heads[j].Slot == slot && Counts(heads[j], slotIsDead, slotHasInsuredBody))
                    return true;
            }

            return false;
        }
    }
}
